using RetroDownfall.Arcanum.Infrastructure.Guild;
using RetroDownfall.Arcanum.Core.Guild;
using Microsoft.Extensions.AI;

using RetroDownfall.Arcanum.Core.Configuration;

using RetroDownfall.Arcanum.Core.Covenant;

using RetroDownfall.Arcanum.Core.Intelligence;

using RetroDownfall.Arcanum.Core.Intelligence.Models;

using RetroDownfall.Arcanum.Core.Lexicon;

using RetroDownfall.Arcanum.Core.Primitives;

using RetroDownfall.Arcanum.Core.Storage;

using RetroDownfall.Arcanum.Core.Storage.Entities;

using RetroDownfall.Arcanum.Core.Weave;
using RetroDownfall.Arcanum.Core.Weave.Tapestry;

using RetroDownfall.Arcanum.Infrastructure.Intelligence;

using RetroDownfall.Arcanum.Infrastructure.Intelligence.Spells;

using RetroDownfall.Arcanum.Infrastructure.Workspaces;

using MeAiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace RetroDownfall.Arcanum.Api.Intelligence;

public sealed partial class WizardIntelligenceProvider
{
    private static readonly AsyncLocal<Action<ContextPreviewAuxiliaryCall>?> PreviewAuxiliaryObserver = new();

    public async Task<Result<ContextPreviewResult>> PreviewContextAsync(
        ContextPreviewRequest request,

        ArcanumInvocationContext invocationContext,

        CancellationToken cancellationToken)

    {
        if (GuildMemoryAccess.IsGuildInvocation)
        {
            return Result<ContextPreviewResult>.Failure(GuildContextUnavailable);
        }

        ArgumentNullException.ThrowIfNull(request);

        ArgumentNullException.ThrowIfNull(invocationContext);

        PingRequest turn = new(
            request.Prompt ?? string.Empty,

            request.Model,

            request.WorkingDirectory ?? string.Empty,

            SessionId: request.SessionId,

            AttachedFiles: request.AttachedFiles,

            OverrideSpellName: request.OverrideSpellName,

            Temperature: request.Temperature,

            TopP: request.TopP,

            MaxOutputTokens: request.MaxOutputTokens,

            Stop: request.Stop,

            Seed: request.Seed,

            ResponseFormat: request.ResponseFormat,

            PresencePenalty: request.PresencePenalty,

            FrequencyPenalty: request.FrequencyPenalty,

            CampaignId: request.CampaignId,

            AdditionalSystemPrompt: request.AdditionalSystemPrompt,

            ScryingFoci: request.ScryingFoci,

            DisableAllTools: request.DisableAllTools,

            UnattendedMode: request.UnattendedMode,

            VerifyCodingChanges: request.VerifyCodingChanges);

        Result preflight = PingRequestPreflightValidator.Validate(
            turn,

            settings.Value);

        if (preflight.IsFailure)

        {
            return Result<ContextPreviewResult>.Failure(preflight.Error);
        }

        // Acquire before provider resolution and auxiliary routing/retrieval, so canonical failure
        // cannot trigger a model or embedding call. The one owned scope also covers resolution errors;
        // the builder below borrows its plan and performs the same admission as a live turn.
        Result<CovenantTurnScope> covenantAcquisition = await BeginCovenantTurnAsync(
                turn,
                invocationContext,
                cancellationToken)
            .ConfigureAwait(false);

        if (covenantAcquisition.IsFailure)
        {
            return covenantAcquisition.Error;
        }

        await using CovenantTurnScope previewCovenantScope = covenantAcquisition.Value;

        ChatClientLease lease;

        using (ChatClientFactory.ResolutionObservation resolution = ChatClientFactory.ObserveResolution(chatClientFactory))
        {
            try

            {
                if (healthTracker is null)

                {
                    lease = await chatClientFactory

                        .ResolveClientAsync(turn.Model, cancellationToken)

                        .ConfigureAwait(false);
                }
                else

                {
                    IReadOnlyList<(ProviderSettings Provider, string CanonicalModelId)> candidates =
                        ProviderResolver.ResolveCandidates(settings.Value, turn.Model, healthTracker);

                    if (candidates.Count == 0)

                    {
                        LogModelResolutionFailure(ChatClientFactory.ResolutionFailureReason.NoConfiguredCandidate);

                        return Result<ContextPreviewResult>.Failure(
                            new Error(ErrorCodes.Hub.Model, PublicModelResolutionFailureMessage));
                    }

                    (ProviderSettings provider, string resolvedModel) = candidates[0];

                    lease = await chatClientFactory

                        .ResolveClientAsync(provider, resolvedModel, cancellationToken)

                        .ConfigureAwait(false);
                }
            }
            catch (InvalidOperationException ex)

            {
                LogModelResolutionFailure(resolution.Consume(ex), ex);

                return Result<ContextPreviewResult>.Failure(
                    new Error(ErrorCodes.Hub.Model, PublicModelResolutionFailureMessage));
            }
        }

        using (lease)

        {
            List<ContextPreviewAuxiliaryCall> auxiliaryCalls = [];

            Action<ContextPreviewAuxiliaryCall>? previousObserver = PreviewAuxiliaryObserver.Value;

            PreviewAuxiliaryObserver.Value = auxiliaryCalls.Add;

            try

            {
                return await BuildContextPreviewAsync(
                    request,

                    turn,

                    invocationContext,

                    previewCovenantScope,

                    lease,

                    auxiliaryCalls,

                    cancellationToken).ConfigureAwait(false);
            }
            finally

            {
                PreviewAuxiliaryObserver.Value = previousObserver;
            }
        }
    }

    private async Task<Result<ContextPreviewResult>> BuildContextPreviewAsync(
        ContextPreviewRequest previewRequest,

        PingRequest turn,

        ArcanumInvocationContext invocationContext,

        CovenantTurnScope previewCovenantScope,

        ChatClientLease lease,

        List<ContextPreviewAuxiliaryCall> auxiliaryCalls,

        CancellationToken cancellationToken)

    {
        Session? thread = await inferenceContextBuilder

            .LoadThreadAsync(turn, cancellationToken)

            .ConfigureAwait(false);

        if (turn.SessionId is not null && thread is null)

        {
            return Result<ContextPreviewResult>.Failure(
                new Error(ErrorCodes.Session.NotFound, "Session was not found."));
        }

        List<MeAiChatMessage> messages = InferenceContextBuilder.BuildInitialMeAiChatMessages(
            turn,

            thread,

            turn.Prompt,

            preserveToolHistory: previewCovenantScope.HistoryTainted,

            useOllamaHistoryRoles: ProviderWorkClientIdentity.Lookup(lease.ChatClient)?.Ollama == true);

        SessionContextPinMaterialization pins =

            sessionContextPinMaterializer is not null && turn.SessionId is { } pinSessionId

                ? await sessionContextPinMaterializer

                    .MaterializeAsync(pinSessionId, turn.WorkingDirectory, cancellationToken)

                    .ConfigureAwait(false)

                : new SessionContextPinMaterialization([], 0, 0);

        InferenceContextBuilder.AppendContentsToLastMessage(messages, pins.Contents);

        string? codexContent = await CodexReader

            .ReadCodexAsync(
                turn.WorkingDirectory,

                ArcanumSettingClamps.EffectiveCodexMaxSizeBytes(),

                cancellationToken)

            .ConfigureAwait(false);

        ResolvedSpell? resolvedSpell = null;

        SemanticSpellRouter.QueryEmbeddingHandoff? routingQuery = null;

        string routingMode;

        bool hasExplicitSpell = !string.IsNullOrWhiteSpace(turn.OverrideSpellName)

            || !string.IsNullOrWhiteSpace(turn.OverrideSpellPath);

        if (previewRequest.NoRetrieval

            && !hasExplicitSpell)

        {
            routingMode = "disabledByNoRetrieval";
        }
        else

        {
            string? spellRoot = Infrastructure.Security.WorkspacePathPolicy.TryNormalizeWorkspace(
                turn.WorkingDirectory,

                out string? normalizedSpellRoot,

                out _)

                ? normalizedSpellRoot

                : null;

            Result<RoutedSpellResolution> routed = await ResolveRoutedSpellAsync(
                turn,

                lease.ChatClient,

                lease.Provider,

                lease.ResolvedModel,

                spellRoot,

                cancellationToken,

                ObserveSemanticRoutingEmbedding).ConfigureAwait(false);

            if (routed.IsFailure)

            {
                return Result<ContextPreviewResult>.Failure(routed.Error);
            }

            resolvedSpell = routed.Value.Spell;

            routingQuery = routed.Value.QueryEmbedding;

            routingMode = previewRequest.NoRetrieval

                ? "explicitOverride"

                : "production";
        }

        RetrievalDiagnostics retrievalDiagnostics = new() { SessionId = turn.SessionId };

        Embedding<float>? queryEmbedding = null;

        SemanticContextChunk[]? semanticContext = null;

        SagaMemory[]? sagaMemories = null;

        SessionAttachmentRetrievedChunk[]? attachmentContext = null;

        TapestryContextNode[]? tapestryContext = null;

        TapestryInvocationSelection? previewTapestrySelection = null;

        TapestryRetrievedNode[]? previewRetrievedTapestry = null;

        IReadOnlyList<LexiconEntryDto>? lexiconEntries = null;

        // A preview owns local admission state and never consumes a live turn's ledger or Session gate.
        using var previewAttachmentState = AttachmentMemoryGateAmbient.BeginTurn();

        ContextMaterializationLedger previewLedger = CreatePreviewMaterializationLedger(turn, pins, previewAttachmentState);

        if (!previewRequest.NoRetrieval)

        {
            previewTapestrySelection = await tapestryInvocationValidator.AuthorizeAsync(turn, invocationContext, cancellationToken).ConfigureAwait(false);

            queryEmbedding = await ResolveRagQueryEmbeddingAsync(turn, previewTapestrySelection is not null, cancellationToken, retrievalDiagnostics, routingQuery).ConfigureAwait(false);

            semanticContext = await RetrieveSemanticContextAsync(turn, queryEmbedding, cancellationToken, retrievalDiagnostics).ConfigureAwait(false);

            // The same invocation context the turn would carry, so the preview reports the candidate
            // set the turn would actually draw on rather than a wider one.
            sagaMemories = await RetrieveSagaMemoriesAsync(queryEmbedding, invocationContext, cancellationToken, retrievalDiagnostics).ConfigureAwait(false);

            attachmentContext = await RetrieveSessionAttachmentContextAsync(
                turn,

                queryEmbedding,

                cancellationToken, retrievalDiagnostics).ConfigureAwait(false);

            attachmentContext = AcceptAttachmentRagMaterializations(previewLedger, attachmentContext, lease.Provider, lease.ResolvedModel);

            semanticContext = AcceptWorkspaceRagMaterializations(previewLedger, semanticContext, lease.Provider, lease.ResolvedModel, turn.SessionId);

            sagaMemories = AcceptSagaMaterializations(previewLedger, sagaMemories, lease.Provider, lease.ResolvedModel, turn.SessionId);

            previewRetrievedTapestry = await RetrieveAuthorizedTapestryAsync(previewTapestrySelection, queryEmbedding,
                lease.Provider, lease.ResolvedModel, cancellationToken, retrievalDiagnostics).ConfigureAwait(false);

            tapestryContext = AcceptTapestryMaterializations(previewLedger, previewRetrievedTapestry,
                lease.Provider, lease.ResolvedModel, turn.SessionId);

            lexiconEntries = await RetrieveLexiconEntriesAsync(
                turn,

                resolvedSpell?.Entities ?? [],

                lease.ChatClient,

                lease.Provider,

                lease.ResolvedModel,

                invocationContext,

                cancellationToken, retrievalDiagnostics).ConfigureAwait(false);
        }

        AttachmentsSettings attachments = settings.Value.ResolveAttachments();

        int maxIndexItems = ArcanumSettingClamps.AttachmentsMaxIndexItemsInPrompt(
            attachments.MaxIndexItemsInPrompt);

        int maxIndexBytes = ArcanumSettingClamps.AttachmentsMaxIndexBytesInPrompt(
            attachments.MaxIndexBytesInPrompt);

        IReadOnlyList<SessionAttachmentIndexItem> attachmentIndex = turn.SessionId is { } attachmentSessionId

            ? await sessionAttachmentStore

                .BuildIndexAsync(attachmentSessionId, maxIndexItems, cancellationToken)

                .ConfigureAwait(false)

            : [];

        CampaignRollupTurnSnapshot? previewCampaign = null;

        if (settings.Value.ResolveIntelligence().EnableCampaignRollups
            && invocationContext.ContextPolicy is not CovenantContextPolicy.None
            && invocationContext.Campaign is { IsCampaignBound: true })
        {
            if (campaignRollups is null)
            {
                return new Error(ErrorCodes.Covenant.Unavailable, "Campaign summary inspection is unavailable.");
            }

            Result<CampaignRollupTurnSnapshot?> prepared = await campaignRollups.PreparePreviewAsync(
                turn, invocationContext, cancellationToken,
                CampaignRollupTurnPreparer.ConfigurationDigest(settings.Value)).ConfigureAwait(false);

            if (prepared.IsFailure)
            {
                return prepared.Error;
            }

            previewCampaign = prepared.Value;
        }

        await using CampaignRollupTurnSnapshot? previewCampaignOwned = previewCampaign;

        // The plan is the unpressured set; dispatch injects only what admission admitted, so the
        // preview assembles the prompt without a single Covenant byte and re-renders below from the
        // admitted content. Rendering the plan first and measuring against it would charge the
        // Covenant for its own bytes.
        SystemPromptDocument BuildPreviewDocument(CovenantPromptContent? covenant, string? sessionSummary = null) =>
            SystemPromptBuilder.BuildDocument(
                turn,

                codexContent,

                resolvedSpell?.Primary,

                attachedFiles: turn.AttachedFiles,

                sessionSummary: sessionSummary,

                dependencySpells: resolvedSpell?.Resonants,

                maxResonantBytes: ArcanumSettingClamps.MaxResonantBytes(
                    ArcanumRuntimeDefaults.Spells.MaxResonantBytes),

                semanticContext: semanticContext,

                sagaMemories: sagaMemories,

                lexiconEntries: lexiconEntries,

                maxLexiconInjectedBytes: ArcanumSettingClamps.LexiconMaxInjectedBytes(
                    settings.Value.ResolveIntelligence().LexiconMaxInjectedBytes),

                sessionAttachmentsIndex: attachmentIndex,

                maxIndexItems: maxIndexItems,

                maxIndexBytes: maxIndexBytes,

                sessionAttachmentContext: attachmentContext,

                tapestryContext: tapestryContext,

                covenant: covenant,

                campaignRollup: previewCampaign?.Artifact?.Content,

                enableCampaignRollups: settings.Value.ResolveIntelligence().EnableCampaignRollups,

                campaignRollupSensitive: previewCampaign?.Artifact?.Sensitivity is ContentSensitivity.CovenantDerived);

        SystemPromptDocument document = BuildPreviewDocument(covenant: null);

        InferenceContextBuilder.PrependDynamicSystemMessage(messages, document.Render());

        List<ContextPreviewTool> excludedTools = [];

        bool modelDeclaresToolsUnsupported = ModelDeclaresToolsUnsupported(lease);

        List<AITool> candidateTools = turn.DisableAllTools
            || modelDeclaresToolsUnsupported
                ? []
                : await BuildToolSetWithMcpAsync(
                    turn,

                    resolvedSpell,

                    turn.SessionId ?? Guid.NewGuid(),

                    Guid.NewGuid(),

                    cancellationToken,

                    excludedTools).ConfigureAwait(false);

        if (modelDeclaresToolsUnsupported)
        {
            excludedTools.Add(
                new ContextPreviewTool(
                    "model:tools",
                    "model",
                    false,
                    $"Model '{lease.ResolvedModel}' declares that it does not support tools."));
        }

        IReadOnlyList<AITool> includedTools = ApplyToolPolicyFilters(turn, candidateTools);

        includedTools = turn.UnattendedMode

            ? FilterToolsForUnattended(includedTools)

            : includedTools;

        includedTools = FilterAskHumanUnlessAvailable(includedTools, humanInteractionAvailable: false);

        List<ContextPreviewTool> tools = BuildPreviewTools(
            turn,

            candidateTools,

            includedTools,

            excludedTools);

        ChatOptions options = CreateInferenceChatOptions(
            includedTools.Count > 0,

            includedTools,

            turn,

            lease);

        ModelCallContext callContext = BuildModelCallContext(lease, turn);

        int threshold = ComputeCompressionThreshold(
            lease.Provider.ContextWindowLimit,

            settings.Value.ResolveIntelligence().ContextWindowCompressionThreshold);

        // Inspection has to answer for the turn that would dispatch, so it runs the same admission in
        // the same order dispatch runs it: against the Covenant-free transcript assembled above, before
        // compression and before a single section is rendered. Reporting the plan instead would show
        // the operator content a real turn might have pressured out, and would leave the pressure
        // counters below permanently zero.
        CovenantDispatchPlan previewDispatch = ResolveCovenantAdmission(
            previewCovenantScope,
            lease,
            turn,
            messages,
            options);

        // Only what admission admitted is rendered, and it is rendered into the same message the model
        // would receive, so the token rows below describe the content the reason strings talk about.
        CovenantPromptContent? previewCovenant = previewDispatch.HasAdmittedContent
            ? previewDispatch.Content
            : null;

        if (previewCovenant is not null && messages.Count > 0 && messages[0].Role == ChatRole.System)
        {
            document = BuildPreviewDocument(previewCovenant);

            messages[0] = new MeAiChatMessage(ChatRole.System, document.Render());
        }

        int beforeCompression = ModelTokenEstimator.EstimateContext(
            new ModelTokenizationRequest(
                lease.Provider,

                lease.ResolvedModel,

                messages,

                options,

                callContext.ReservedAnswerTokens,

                callContext.ReservedReasoningTokens)).TotalTokens;

        (bool compressed, List<MeAiChatMessage> finalMessages) =

            inferenceContextBuilder.TryApplyContextCompressionIfNeeded(
                new ContextCompressionRequest

                {
                    Request = turn,

                    Messages = messages,

                    Thread = thread,

                    NewUserPrompt = turn.Prompt,

                    PreserveToolHistory = previewCovenantScope.HistoryTainted,

                    Lease = lease,

                    ChatOptions = options,

                    CodexContent = codexContent,

                    ActiveSpell = resolvedSpell?.Primary,

                    DependencySpells = resolvedSpell?.Resonants,

                    ReservedAnswerTokens = callContext.ReservedAnswerTokens,

                    ReservedReasoningTokens = callContext.ReservedReasoningTokens,

                    AppendedContents = pins.Contents,

                    SemanticContext = semanticContext,

                    SagaMemories = sagaMemories,

                    SessionAttachmentContext = attachmentContext,

                    TapestryContext = tapestryContext,

                    LexiconEntries = lexiconEntries,

                    SessionAttachmentsIndex = attachmentIndex,

                    MaxIndexItems = maxIndexItems,

                    MaxIndexBytes = maxIndexBytes,

                    ScryingFoci = turn.ScryingFoci,

                    // A compressed rebuild asks the builder for a fresh prompt, and without this the
                    // preview answers about a turn with no Covenant on exactly the long sessions the
                    // agreement matters most for. It carries the admitted content rather than the plan,
                    // because that is what this turn would send. The dispatch path does the same.
                    Covenant = previewCovenant,

                    CampaignRollup = previewCampaign?.Artifact,

                    EnableCampaignRollups = settings.Value.ResolveIntelligence().EnableCampaignRollups,
                });

        SystemPromptBuildResult selectedBuild = (compressed
            ? BuildPreviewDocument(previewCovenant, thread?.Summary)
            : document).BuildResult();

        if (compressed)
        {
            finalMessages[0] = new MeAiChatMessage(ChatRole.System, selectedBuild.Prompt);
        }

        // The attribution map is the only producer of the two Covenant token lanes. Without it the
        // estimator emits a zero-token CovenantProposed row and inspection reports "no effective
        // content" for a prompt that is carrying the operator's standing agreement.
        ContextTokenBreakdown Measure(IReadOnlyList<MeAiChatMessage> candidate) => ModelTokenEstimator.EstimateContext(
            new ModelTokenizationRequest(
                lease.Provider,

                lease.ResolvedModel,

                candidate,

                options,

                callContext.ReservedAnswerTokens,

                callContext.ReservedReasoningTokens,

                selectedBuild.Attribution));

        ContextTokenBreakdown breakdown = Measure(finalMessages);

        int contextLimit = ArcanumSettingClamps.ContextWindowLimit(lease.Provider.ContextWindowLimit);

        if (breakdown.TotalTokensForAdmission > contextLimit)
        {
            // Preview uses the same complete-exchange eviction as dispatch, with no provider
            // call, persisted mutation or dispatch-rejection metric from this diagnostic read.
            ToolLoopProgressDetector progress = new();

            _ = TurnContextGuards.TryTrimOldestToolExchanges(
                finalMessages, candidate => TurnContextGuards.TrimMeasurement.FromBreakdown(Measure(candidate)),
                contextLimit, progress, TurnContextGuards.TrimMeasurement.FromBreakdown(breakdown));

            breakdown = Measure(finalMessages) with { ToolEvidenceEviction = progress.Eviction };
        }

        // The counters live on the breakdown the reason-builder reads. On the dispatch path a ledger
        // merges them in; the preview has no ledger, so the admission's own numbers are merged here
        // rather than left at their defaults.
        breakdown = breakdown with
        {
            DroppedCovenantProposed = previewDispatch.Admission?.ProposedRemovals ?? 0,

            DroppedCovenantProposedTokens = previewDispatch.Admission is { } previewAdmission
                ? (int)Math.Min(int.MaxValue, previewAdmission.PressuredProposedTokens)
                : 0,

            CovenantConfirmedNoFit = previewDispatch.Admission is { ConfirmedAdmitted: false },
        };

        List<ContextPreviewSource> sources = BuildPreviewSources(
            breakdown,

            previewRequest,

            turn,

            finalMessages,

            retrievalDiagnostics);

        ContextPreviewContent? content = previewRequest.ShowContent

            ? new ContextPreviewContent(
                finalMessages.FirstOrDefault(static message => message.Role == ChatRole.System)?.Text

                    ?? string.Empty,

                [.. finalMessages

                    .Where(static message => message.Role != ChatRole.System)

                    .Select(static message => new CoreChatMessage(
                        message.Role.ToString().ToLowerInvariant(),

                        message.Text ?? string.Empty))])

            : null;

        ContextPreviewResult result = new(
            lease.Provider.Name,

            lease.ResolvedModel,

            ArcanumSettingClamps.ContextWindowLimit(lease.Provider.ContextWindowLimit),

            resolvedSpell?.Primary?.Name,

            routingMode,

            previewRequest.NoRetrieval

                && resolvedSpell?.Primary is not null

                ? "The explicit Spell override was resolved while automatic routing and retrieval were skipped."

                : previewRequest.NoRetrieval

                ? "Automatic Spell routing was skipped because noRetrieval was requested."

                : resolvedSpell?.Primary is null

                    ? "Production routing completed without selecting a Spell."

                    : "Production routing selected the effective Spell.",

            [.. resolvedSpell?.Resonants.Select(static spell => spell.Name) ?? []],

            tools,

            sources,

            new ContextPreviewCompression(
                compressed,

                threshold,

                compressed

                    ? "Session history exceeded the production threshold and the available summary was applied."

                    : beforeCompression > threshold

                        ? "Threshold exceeded, but no usable session summary was available."

                        : "Context is below the production compression threshold."),

            auxiliaryCalls,

            new ContextPreviewTokenSummary(
                breakdown.InputTokens,

                breakdown.TotalTokens,

                breakdown.ReservedAnswerTokens,

                breakdown.OverallClassification,

                breakdown.Profile.ProfileId),

            content);

        if (previewCampaign is not null)
        {
            Result valid = await previewCampaign.ValidateAsync(cancellationToken).ConfigureAwait(false);

            if (valid.IsFailure)
            {
                return valid.Error;
            }
        }

        if (CreateTapestryObservation(previewTapestrySelection, queryEmbedding, previewRetrievedTapestry, tapestryContext)
            is TapestryRetrievalObservation observation)
        {
            Result valid = await tapestryInvocationValidator.ValidateAsync(observation, cancellationToken).ConfigureAwait(false);

            if (valid.IsFailure) return valid.Error;
        }

        return Result<ContextPreviewResult>.Success(result);
    }

    private static int ComputeCompressionThreshold(int contextWindowLimit, int thresholdPercent)

    {
        int limit = ArcanumSettingClamps.ContextWindowLimit(contextWindowLimit);

        int percent = ArcanumSettingClamps.ContextWindowCompressionThreshold(thresholdPercent);

        return int.CreateSaturating((long)limit * percent / 100L);
    }

    private void ObserveSemanticRoutingEmbedding(string purpose, int inputCount)

    {
        EmbeddingSettings embeddingSettings = settings.Value.ResolveEmbeddings();

        PreviewAuxiliaryObserver.Value?.Invoke(
            new ContextPreviewAuxiliaryCall(
                purpose,

                true,

                embeddingSettings.Provider,

                embeddingSettings.Model,

                null,

                TokenEstimateClassification.Unknown,

                $"The semantic Spell router embedded {inputCount} input(s); this provider does not report token usage."));
    }

    private static List<ContextPreviewTool> BuildPreviewTools(
        PingRequest request,

        IReadOnlyList<AITool> candidates,

        IReadOnlyList<AITool> included,

        IReadOnlyList<ContextPreviewTool> excluded)

    {
        HashSet<string> includedNames = included

            .Select(static tool => tool.Name)

            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        List<ContextPreviewTool> result = [.. excluded];

        result.AddRange(candidates

            .Select(tool => new ContextPreviewTool(
                tool.Name,

                ResolveToolSource(tool),

                includedNames.Contains(tool.Name),

                includedNames.Contains(tool.Name)

                    ? "Advertised by the production tool policy."

                    : "Excluded by the effective turn tool policy or attended-interaction requirement."))

            .ToList());

        if (ShouldDisableMcpTools(request))

        {
            result.Add(new ContextPreviewTool(
                "mcp:*",

                "mcp",

                false,

                "MCP tools are disabled for this turn."));
        }

        result.Add(new ContextPreviewTool(
            "ask_human",

            "native",

            false,

            "Context preview has no live attended response channel."));

        return [.. result

            .GroupBy(static tool => tool.Name, StringComparer.OrdinalIgnoreCase)

            .Select(static group => group.First())

            .OrderBy(static tool => tool.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static string ResolveToolSource(AITool tool)

    {
        string typeName = tool.GetType().Name;

        if (typeName.Contains("Mcp", StringComparison.OrdinalIgnoreCase))

        {
            return "mcp";
        }

        return typeName.Contains("Spell", StringComparison.OrdinalIgnoreCase)

            ? "spell"

            : "native";
    }

    internal static List<ContextPreviewSource> BuildPreviewSources(
        ContextTokenBreakdown breakdown,

        ContextPreviewRequest request,

        PingRequest turn,

        IReadOnlyList<MeAiChatMessage> messages) =>
        BuildPreviewSources(breakdown, request, turn, messages, null);

    private static List<ContextPreviewSource> BuildPreviewSources(
        ContextTokenBreakdown breakdown,

        ContextPreviewRequest request,

        PingRequest turn,

        IReadOnlyList<MeAiChatMessage> messages,

        RetrievalDiagnostics? diagnostics)

    {
        string? systemContent = request.ShowContent

            ? messages.FirstOrDefault(static message => message.Role == ChatRole.System)?.Text

            : null;

        List<ContextPreviewSource> result = [];

        foreach (ContextTokenComponent component in breakdown.Components)

        {
            bool retrievalSource = component.Source is

                ContextTokenSource.WorkspaceRag

                or ContextTokenSource.AttachmentRag

                or ContextTokenSource.TapestryRag

                or ContextTokenSource.LexiconSaga;

            bool included = component.Estimate.TokenCount > 0;

            string reason = ResolveSourceReason(
                component.Source,

                included,

                retrievalSource,

                request,

                turn);

            if (!included && !request.NoRetrieval && diagnostics?.Describe(component.Source) is { } observedReason)
            {
                reason = observedReason;
            }

            // Covenant pressure is reported on the lane it actually happened to. Folding it into the
            // generic "dropped" total would let a reader conclude the operator's own Confirmed
            // content had been trimmed, which admission never does.
            if (component.Source is ContextTokenSource.CovenantProposed && breakdown.HasCovenantPressure)
            {
                reason = $"{breakdown.DroppedCovenantProposed} proposed "
                    + $"{(breakdown.DroppedCovenantProposed == 1 ? "entry" : "entries")} "
                    + $"({breakdown.DroppedCovenantProposedTokens} tokens) were pressured out by the "
                    + "context budget; Confirmed content is never evicted.";
            }

            // A refusal withholds the section whole, Confirmed included. Left unsaid, this lane just
            // reports zero tokens, which an operator reads as "this installation has no Covenant"
            // rather than "this turn could not carry the one it has".
            if (component.Source is ContextTokenSource.CovenantConfirmed && breakdown.CovenantConfirmedNoFit)
            {
                reason = "The Covenant did not fit this turn's context budget and was withheld "
                    + "entirely; Confirmed content is admitted all-or-nothing, so nothing was trimmed "
                    + "and nothing was sent.";
            }

            string? content = request.ShowContent

                && component.Source == ContextTokenSource.SystemCodexSpell

                    ? systemContent

                    : null;

            result.Add(new ContextPreviewSource(
                component.Source,

                component.Estimate.TokenCount,

                component.Estimate.Classification,

                included,

                reason,

                content));
        }

        return result;
    }

    private static string ResolveSourceReason(
        ContextTokenSource source,

        bool included,

        bool retrievalSource,

        ContextPreviewRequest request,

        PingRequest turn)

    {
        if (request.NoRetrieval && retrievalSource)

        {
            return "Skipped because noRetrieval was requested.";
        }

        if (included)

        {
            return "Included by production context assembly.";
        }

        return source switch

        {
            ContextTokenSource.History when turn.SessionId is null =>

                "No Session was selected, so no history is available.",

            ContextTokenSource.ExplicitAttachments when turn.SessionId is null =>

                "No Session was selected, so explicit attachments are unavailable.",

            ContextTokenSource.AttachmentRag when turn.SessionId is null =>

                "No Session was selected, so attachment retrieval is unavailable.",

            ContextTokenSource.WorkspaceRag when string.IsNullOrWhiteSpace(turn.WorkingDirectory) =>

                "No Workspace was selected, so workspace retrieval is unavailable.",

            _ => "No effective content was available for this source.",
        };
    }
}
