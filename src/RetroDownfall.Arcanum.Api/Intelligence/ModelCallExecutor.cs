using RetroDownfall.Arcanum.Core.Weave.Tapestry;
using RetroDownfall.Arcanum.Infrastructure.Weave;
using System.Diagnostics;
using RetroDownfall.Arcanum.Api.Intelligence.MemoryDelegation;
using RetroDownfall.Arcanum.Core.Intelligence.MemoryDelegation;
using RetroDownfall.Arcanum.Core.Covenant;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Telemetry;
using RetroDownfall.Arcanum.Api.Intelligence.Subagents;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>
/// Default provider-call boundary. When supplied a <see cref="ModelCallContext"/>, it creates the
/// single authoritative pre-call breakdown, enforces admission before provider I/O, and reconciles
/// provider-reported input usage without replacing the estimate.
/// </summary>
public sealed partial class ModelCallExecutor : IModelCallExecutor
{
    private static readonly TimeSpan ProviderActivityInterval = TimeSpan.FromSeconds(30);

    private readonly IModelTokenEstimator? _tokenEstimator;

    private readonly IOptionsMonitor<ArcanumSettings>? _settings;

    private readonly bool _allowUnaccountedCompatibilityCalls;

    private readonly ILogger? _logger;

    private readonly PromptCacheDispatchValidator? _promptCacheDispatchValidator;

    private readonly ITapestryProviderValidator? _tapestryValidator;

    private readonly TapestryInvocationValidator? _tapestryInvocationValidator;

    internal ProviderWorkCoordinator? WorkCoordinator { get; }

    public ModelCallExecutor(IModelTokenEstimator tokenEstimator)
        : this(tokenEstimator, settings: null, logger: (ILogger?)null)
    {
    }

    public ModelCallExecutor(
        IModelTokenEstimator tokenEstimator,
        IOptionsMonitor<ArcanumSettings>? settings,
        ProviderWorkCoordinator? providerWorkCoordinator = null)
        : this(tokenEstimator, settings, logger: (ILogger?)null)
    {
        WorkCoordinator = providerWorkCoordinator;
    }

    public ModelCallExecutor(IModelTokenEstimator tokenEstimator, IOptionsMonitor<ArcanumSettings>? settings,
        ILogger<ModelCallExecutor> logger, PromptCacheDispatchValidator? promptCacheDispatchValidator = null)
        : this(tokenEstimator, settings, (ILogger?)logger, promptCacheDispatchValidator, null)
    {
    }

    public ModelCallExecutor(IModelTokenEstimator tokenEstimator, IOptionsMonitor<ArcanumSettings>? settings,
        ILogger<ModelCallExecutor> logger, PromptCacheDispatchValidator? promptCacheDispatchValidator,
        ITapestryProviderValidator? tapestryValidator)
        : this(tokenEstimator, settings, (ILogger?)logger, promptCacheDispatchValidator, tapestryValidator)
    {
    }

    internal ModelCallExecutor(IModelTokenEstimator tokenEstimator, IOptionsMonitor<ArcanumSettings>? settings,
        ILogger? logger, PromptCacheDispatchValidator? promptCacheDispatchValidator = null)
        : this(tokenEstimator, settings, logger, promptCacheDispatchValidator, null)
    {
    }

    public ModelCallExecutor(IModelTokenEstimator tokenEstimator, IOptionsMonitor<ArcanumSettings>? settings,
        ILogger<ModelCallExecutor> logger, PromptCacheDispatchValidator? promptCacheDispatchValidator,
        ITapestryProviderValidator? tapestryValidator, TapestryInvocationValidator tapestryInvocationValidator,
        ProviderWorkCoordinator? providerWorkCoordinator = null)
        : this(tokenEstimator, settings, (ILogger?)logger, promptCacheDispatchValidator, tapestryValidator, tapestryInvocationValidator)
    {
        WorkCoordinator = providerWorkCoordinator;
    }

    internal ModelCallExecutor(IModelTokenEstimator tokenEstimator, IOptionsMonitor<ArcanumSettings>? settings,
        ILogger? logger, PromptCacheDispatchValidator? promptCacheDispatchValidator, ITapestryProviderValidator? tapestryValidator)
        : this(tokenEstimator, settings, logger, promptCacheDispatchValidator, tapestryValidator, null)
    {
    }

    internal ModelCallExecutor(IModelTokenEstimator tokenEstimator, IOptionsMonitor<ArcanumSettings>? settings,
        ILogger? logger, PromptCacheDispatchValidator? promptCacheDispatchValidator, ITapestryProviderValidator? tapestryValidator,
        TapestryInvocationValidator? tapestryInvocationValidator)
    {
        _tokenEstimator = tokenEstimator ?? throw new ArgumentNullException(nameof(tokenEstimator));
        _settings = settings;
        _promptCacheDispatchValidator = promptCacheDispatchValidator;
        _tapestryValidator = tapestryValidator;
        _tapestryInvocationValidator = tapestryInvocationValidator;
        _logger = logger;
    }

    internal ModelCallExecutor(ILogger? logger = null)
    {
        _allowUnaccountedCompatibilityCalls = true;
        _logger = logger;
    }

    internal enum FailureOrigin
    {
        Unknown,

        LocalAdmission,

        ModelInvocation,

        LocalFinalization,

        LocalPipeline,
    }

    // One explicit native Wizard call, never ambient or serialized. Observations grant no authority.
    internal sealed class FailureObservation : IDisposable
    {
        private WeakReference<Exception>? _failure;

        // 0 fresh, 1 active, 2 completed, 3 disposed. No transition can revive an observation.
        private int _state;

        internal FailureOrigin Stage { get; set; } = FailureOrigin.LocalAdmission;

        internal FailureOrigin RecordedOrigin { get; private set; }

        internal string ModelCallId { get; set; } = string.Empty;

        internal ModelCallPurpose Purpose { get; set; }

        internal void Begin()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
                throw new InvalidOperationException("A call observation cannot be reused or reactivated.");
        }

        internal void Capture(Exception failure)
        {
            if (Volatile.Read(ref _state) != 1) return;

            if (_failure?.TryGetTarget(out Exception? previous) == true && ReferenceEquals(previous, failure)) return;

            _failure = new(failure);

            RecordedOrigin = Stage;
        }

        internal FailureOrigin OriginOf(Exception? failure) =>
            failure is null ? RecordedOrigin
                : _failure?.TryGetTarget(out Exception? recorded) == true && ReferenceEquals(recorded, failure)
                    ? RecordedOrigin : FailureOrigin.Unknown;

        internal void End() => Interlocked.CompareExchange(ref _state, 2, 1);

        public void Dispose()
        {
            Interlocked.Exchange(ref _state, 3);

            _failure = null;

            RecordedOrigin = FailureOrigin.Unknown;

            ModelCallId = string.Empty;
        }
    }

    public Task<ModelCallOutcome> ExecuteBufferedAsync(
        IChatClient chatClient, IList<ChatMessage> messages, ChatOptions options, ITurnBudget budget,
        ModelCallPurpose purpose, CancellationToken cancellationToken, ModelCallContext? context = null) =>
        ExecuteBufferedCoreAsync(chatClient, messages, options, budget, purpose, cancellationToken, context, null, null);

    internal Task<ModelCallOutcome> ExecuteAccountedBufferedAsync(
        IChatClient chatClient, IList<ChatMessage> messages, ChatOptions options, ITurnBudget budget,
        ModelCallPurpose purpose, CancellationToken cancellationToken, ModelCallContext? context, MemoryDelegationUsageCommit? usageCommit) =>
        ExecuteBufferedCoreAsync(chatClient, messages, options, budget, purpose, cancellationToken, context, null, usageCommit);

    internal async Task<ModelCallOutcome> ExecuteObservedBufferedAsync(
        IChatClient chatClient, IList<ChatMessage> messages, ChatOptions options, ITurnBudget budget,
        ModelCallPurpose purpose, CancellationToken cancellationToken, ModelCallContext? context, FailureObservation observation, MemoryDelegationUsageCommit? usageCommit)
    {
        observation.Begin();

        try
        {
            return await ExecuteBufferedCoreAsync(chatClient, messages, options, budget, purpose, cancellationToken, context, observation, usageCommit).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            observation.Capture(ex);

            throw;
        }
        finally
        {
            observation.End();
        }
    }

    public IAsyncEnumerable<ModelCallUpdate> ExecuteStreamingAsync(
        IChatClient chatClient, IList<ChatMessage> messages, ChatOptions options, ITurnBudget budget,
        ModelCallPurpose purpose, CancellationToken cancellationToken, ModelCallContext? context = null) =>
        ExecuteStreamingCoreAsync(chatClient, messages, options, budget, purpose, cancellationToken, context, null);

    internal async IAsyncEnumerable<ModelCallUpdate> ExecuteObservedStreamingAsync(
        IChatClient chatClient, IList<ChatMessage> messages, ChatOptions options, ITurnBudget budget,
        ModelCallPurpose purpose, [EnumeratorCancellation] CancellationToken cancellationToken,
        ModelCallContext? context, FailureObservation observation)
    {
        observation.Begin();

        IAsyncEnumerator<ModelCallUpdate> enumerator = ExecuteStreamingCoreAsync(
            chatClient, messages, options, budget, purpose, cancellationToken, context, observation).GetAsyncEnumerator(cancellationToken);

        try
        {
            while (true)
            {
                bool moved;

                try
                {
                    moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    observation.Capture(ex);

                    throw;
                }

                if (!moved) break;

                yield return enumerator.Current;
            }
        }
        finally
        {
            try
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                observation.Capture(ex);

                throw;
            }
            finally
            {
                observation.End();
            }
        }
    }

    private async Task<ModelCallOutcome> ExecuteBufferedCoreAsync(
        IChatClient chatClient,
        IList<ChatMessage> messages,
        ChatOptions options,
        ITurnBudget budget,
        ModelCallPurpose purpose,
        CancellationToken cancellationToken,
        ModelCallContext? context, FailureObservation? observation, MemoryDelegationUsageCommit? usageCommit)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(budget);

        context = SuppressSensitiveCachePlan(context);

        if (ValidatePrecomputedBreakdown(messages, options, context) is { } staleError)
        {
            return ModelCallOutcome.Failed(new ModelCallFailure(
                purpose,
                string.Empty,
                staleError,
                Cause: null));
        }

        if (ValidatePromptCachePlan(messages, context) is { } cachePlanError)
        {
            return ModelCallOutcome.Failed(new ModelCallFailure(
                purpose,
                string.Empty,
                cachePlanError,
                Cause: null));
        }

        ContextTokenBreakdown? breakdown = EstimateAndRecord(messages, options, context);
        Result admission = CheckAdmission(breakdown, context);
        if (admission.IsFailure)
        {
            return ModelCallOutcome.Failed(new ModelCallFailure(
                purpose,
                string.Empty,
                admission.Error,
                Cause: null));
        }

        string modelCallId = Guid.NewGuid().ToString("N");

        if (observation is not null)
        {
            observation.ModelCallId = modelCallId;

            observation.Purpose = purpose;
        }

        ProviderCallPayload providerPayload = CreateProviderCallPayload(
            messages,
            options,
            context);

        try
        {
            using IDisposable? providerWork = await EnterProviderWorkAsync(chatClient, context?.Provider, cancellationToken).ConfigureAwait(false);

            SubagentExecutionAmbient.Tracker?.BeginModelCall();

            if (await ValidateDispatchAsync(chatClient, messages, options, context, cancellationToken).ConfigureAwait(false) is { } dispatchError)
            {
                return ModelCallOutcome.Failed(new ModelCallFailure(purpose, modelCallId, dispatchError.Error, Cause: null, dispatchError.RetryDirective));
            }

            using PromptCacheDispatchPolicy.Scope? dispatchScope = EnterPromptCacheDispatchScope(chatClient, messages, options, context, cancellationToken);

            using var retrievalScope = EnterTapestryDispatchScope(context);

            var protectedAdmission = await AdmitProtectedAsync(context, cancellationToken).ConfigureAwait(false);

            if (protectedAdmission.IsFailure)
                return ModelCallOutcome.Failed(new ModelCallFailure(purpose, modelCallId, protectedAdmission.Error, Cause: null));

            await using MemoryDelegationEffect? effect = protectedAdmission.Value;

            using CancellationTokenSource? protectedCancellation = effect is null ? null
                : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, effect.Revocation);

            CancellationToken providerToken = protectedCancellation?.Token ?? cancellationToken;

            providerToken.ThrowIfCancellationRequested();

            Result tapestryValidation = await ValidateTapestryAsync(context, providerToken).ConfigureAwait(false);

            if (tapestryValidation.IsFailure)
                return ModelCallOutcome.Failed(new ModelCallFailure(purpose, modelCallId, tapestryValidation.Error, Cause: null));

            ChatResponse response;

            try
            {
                InferenceWorkAttempt.ThrowIfDispatchCancelled(providerToken);

                if (observation is not null) observation.Stage = FailureOrigin.ModelInvocation;

                if (context?.GuildBinding is GuildProviderCallBinding guild)
                {
                    Result<ChatResponse> dispatched = await guild.SendAsync(chatClient, providerPayload.Messages,
                        providerPayload.Options, context, providerToken).ConfigureAwait(false);

                    if (dispatched.IsFailure)
                        return ModelCallOutcome.Failed(new ModelCallFailure(purpose, modelCallId, dispatched.Error, Cause: null)
                        { HasUncertainProviderEffect = guild.PossiblyDispatched });

                    response = dispatched.Value;
                }
                else
                {
                    try
                    {
                        response = await chatClient.GetResponseAsync(
                            providerPayload.Messages, providerPayload.Options, providerToken).ConfigureAwait(false);
                    }
                    catch (Exception refusal) when (ProviderWorkClientIdentity.Lookup(chatClient)?.TryConsumeNoSend(refusal) == true)
                    {
                        return ModelCallOutcome.Failed(new ModelCallFailure(purpose, modelCallId,
                            new Error(ErrorCodes.Hub.Error, "The configured local runtime route changed before transport."), Cause: null, ModelCallRetryDirective.None));
                    }
                }
            }
            catch (AggregateException ex) when (retrievalScope.IsTerminalRefusal(ex) || dispatchScope?.IsTerminalRefusal(ex) == true)
            {
                PromptCacheDispatchException refusal = retrievalScope.IsTerminalRefusal(ex) ? retrievalScope.Refusal! : dispatchScope!.Refusal!;

                return ModelCallOutcome.Failed(new ModelCallFailure(purpose, modelCallId, refusal.Error, Cause: null, refusal.RetryDirective)
                { HasUncertainProviderEffect = refusal.HasUncertainProviderEffect });
            }
            catch (Exception ex)
            {
                observation?.Capture(ex);

                throw;
            }
            finally
            {
                if (observation is not null) observation.Stage = FailureOrigin.LocalFinalization;
            }

            await CommitProtectedUsageAsync(context, response.Usage).ConfigureAwait(false);

            // Independent accounting handoff, never diagnostic provenance. The protected owner is
            // acknowledged first; re-observing the same commit Task cannot duplicate its ledger row.
            if (usageCommit is not null) await usageCommit.CommitAsync(response.Usage).ConfigureAwait(false);

            (ReasoningOutputMode? requestedOutput, ReasoningOutputMode effectiveOutput) =
                ResolveReasoningOutput(options, purpose);
            ModelCallReasoningResult reasoning = ExtractReasoning(
                response,
                requestedOutput,
                effectiveOutput);
            breakdown = ReconcileAndRecord(breakdown, response.Usage, context);
            RecordPromptCacheMetrics(context, purpose, response.Usage);
            RecordDelegatedUsage(context, response.Usage);

            if (effect is not null) providerToken.ThrowIfCancellationRequested();

            return ModelCallOutcome.Success(
                new ModelCallResult(
                    purpose,
                    modelCallId,
                    response,
                    response.Usage,
                    reasoning,
                    breakdown));
        }
        catch (PromptCacheDispatchException ex)
        {
            return ModelCallOutcome.Failed(new ModelCallFailure(purpose, modelCallId, ex.Error, Cause: null, ex.RetryDirective)
            { HasUncertainProviderEffect = ex.HasUncertainProviderEffect });
        }
        catch (ProviderWorkDeferredException)
        {
            throw;
        }
        catch (OperationCanceledException) when (InferenceWorkAttempt.IsCancellationRequested(cancellationToken))
        {
            throw;
        }
        catch (Exception ex)
        {
            observation?.Capture(ex);

            if (observation is null) LogModelCallFailure(modelCallId, purpose, context, ex);

            return ModelCallOutcome.Failed(new ModelCallFailure(
                purpose,
                modelCallId,
                new Error(
                    ErrorCodes.Hub.Error,
                    PublicInferenceErrorMessages.NativeGenericFailure),
                context?.ProtectedBinding is null ? ex : null)
            {
                IsConnectivityFailure = context?.ProtectedBinding is MemoryDelegationProtection protection
                    && !protection.Revocation.IsCancellationRequested
                    && ProviderFailureClassifier.IsConnectivityFailure(ex, cancellationToken),
                HasUncertainProviderEffect = context?.GuildBinding is GuildProviderCallBinding { PossiblyDispatched: true },
            });
        }
    }

    private async IAsyncEnumerable<ModelCallUpdate> ExecuteStreamingCoreAsync(
        IChatClient chatClient,
        IList<ChatMessage> messages,
        ChatOptions options,
        ITurnBudget budget,
        ModelCallPurpose purpose,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        ModelCallContext? context, FailureObservation? observation)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(budget);

        if (context?.GuildBinding is not null)
        {
            yield return new ModelCallFailureUpdate(purpose, string.Empty,
                new Error(ErrorCodes.Guild.AuthorityUnavailable, "Guild streaming requires a qualified streaming effect adapter."));

            yield break;
        }

        context = SuppressSensitiveCachePlan(context);

        if (ValidatePrecomputedBreakdown(messages, options, context) is { } staleError)
        {
            yield return new ModelCallFailureUpdate(
                purpose,
                string.Empty,
                staleError);
            yield break;
        }

        if (ValidatePromptCachePlan(messages, context) is { } cachePlanError)
        {
            yield return new ModelCallFailureUpdate(
                purpose,
                string.Empty,
                cachePlanError);
            yield break;
        }

        ContextTokenBreakdown? breakdown = EstimateAndRecord(messages, options, context);
        Result admission = CheckAdmission(breakdown, context);
        if (admission.IsFailure)
        {
            yield return new ModelCallFailureUpdate(
                purpose,
                string.Empty,
                admission.Error);
            yield break;
        }

        string modelCallId = Guid.NewGuid().ToString("N");

        if (observation is not null)
        {
            observation.ModelCallId = modelCallId;

            observation.Purpose = purpose;
        }

        ProviderCallPayload providerPayload = CreateProviderCallPayload(
            messages,
            options,
            context);
        (ReasoningOutputMode? requestedOutput, ReasoningOutputMode effectiveOutput) =
            ResolveReasoningOutput(providerPayload.Options, purpose);

        if (breakdown is not null)
        {
            yield return new ModelCallContextUpdate(purpose, modelCallId, breakdown);
        }

        UsageDetails? finalUsage = null;

        UsageDetails? protectedUsage = null;

        using IDisposable? providerWork = await EnterProviderWorkAsync(chatClient, context?.Provider, cancellationToken).ConfigureAwait(false);

        SubagentExecutionAmbient.Tracker?.BeginModelCall();

        var dispatchError = await ValidateDispatchAsync(chatClient, messages, options, context, cancellationToken).ConfigureAwait(false);

        if (dispatchError is not null)
        {
            yield return new ModelCallFailureUpdate(purpose, modelCallId, dispatchError.Value.Error, dispatchError.Value.RetryDirective);

            yield break;
        }

        var protectedAdmission = await AdmitProtectedAsync(context, cancellationToken).ConfigureAwait(false);

        if (protectedAdmission.IsFailure)
        {
            yield return new ModelCallFailureUpdate(purpose, modelCallId, protectedAdmission.Error);

            yield break;
        }

        await using MemoryDelegationEffect? effect = protectedAdmission.Value;

        using CancellationTokenSource? protectedCancellation = effect is null ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, effect.Revocation);

        CancellationToken providerToken = protectedCancellation?.Token ?? cancellationToken;

        providerToken.ThrowIfCancellationRequested();

        Result tapestryValidation = await ValidateTapestryAsync(context, providerToken).ConfigureAwait(false);

        if (tapestryValidation.IsFailure)
        {
            yield return new ModelCallFailureUpdate(purpose, modelCallId, tapestryValidation.Error);

            yield break;
        }

        long callStartedAt = Stopwatch.GetTimestamp();

        long? lastActivityReportedAt = null;

        long? firstActivityMilliseconds = null;

        long elapsedMilliseconds;

        try
        {
            InferenceWorkAttempt.ThrowIfDispatchCancelled(providerToken);

            if (observation is not null) observation.Stage = FailureOrigin.ModelInvocation;

            await using IAsyncEnumerator<ChatResponseUpdate> stream = chatClient.GetStreamingResponseAsync(
                providerPayload.Messages, providerPayload.Options, providerToken).GetAsyncEnumerator(providerToken);

            if (observation is not null) observation.Stage = FailureOrigin.LocalFinalization;

            yield return new ModelCallProgressUpdate(purpose,
                new ProviderCallProgress(modelCallId, ProviderCallPhase.Started, ElapsedMilliseconds: 0));

            while (true)
            {
                var next = await MoveNextProviderUpdateAsync(stream, chatClient, messages, options, context, providerToken, observation).ConfigureAwait(false);

                if (next.Refusal is { } refusal)
                {
                    yield return new ModelCallFailureUpdate(purpose, modelCallId, refusal.Error, refusal.RetryDirective)
                    { HasUncertainProviderEffect = refusal.HasUncertainProviderEffect };

                    yield break;
                }

                if (next.HasUpdate)
                {
                    // A completed MoveNext already delivered these counts even when its token was
                    // revoked concurrently. Capture them before refusing any protected payload.
                    foreach (UsageContent observed in stream.Current.Contents.OfType<UsageContent>())
                        if (observed.Details is { } details)
                        {
                            finalUsage = details;
                            if (context?.ProtectedBinding is MemoryDelegationProtection)
                                (protectedUsage ??= new()).Add(new UsageDetails
                                {
                                    InputTokenCount = details.InputTokenCount,
                                    OutputTokenCount = details.OutputTokenCount,
                                    TotalTokenCount = details.TotalTokenCount,
                                    CachedInputTokenCount = details.CachedInputTokenCount,
                                    ReasoningTokenCount = details.ReasoningTokenCount,
                                });
                        }
                }

                if (effect is not null) providerToken.ThrowIfCancellationRequested();

                if (!next.HasUpdate) break;

                ChatResponseUpdate update = stream.Current;

                long updateObservedAt = Stopwatch.GetTimestamp();

                bool reportActivity = (lastActivityReportedAt is not { } lastReported
                    || Stopwatch.GetElapsedTime(lastReported, updateObservedAt) >= ProviderActivityInterval)
                    && update.Contents.Any(static content => content is TextContent { Text.Length: > 0 }
                        or TextReasoningContent { Text.Length: > 0 }
                        or TextReasoningContent { ProtectedData.Length: > 0 }
                        or FunctionCallContent { Name.Length: > 0 });

                if (update.Contents is { Count: > 0 })
                {
                    foreach (AIContent content in update.Contents)
                    {
                        switch (content)
                        {
                            case TextContent { Text.Length: > 0 } text:
                                yield return new ModelCallTextDelta(purpose, modelCallId, text.Text);
                                break;

                            case TextReasoningContent reasoning:
                                yield return new ModelCallReasoningUpdate(
                                    purpose,
                                    modelCallId,
                                    effectiveOutput == ReasoningOutputMode.None
                                        ? string.Empty
                                        : reasoning.Text ?? string.Empty,
                                    requestedOutput,
                                    effectiveOutput,
                                    !string.IsNullOrEmpty(reasoning.ProtectedData));
                                break;

                            case UsageContent usageContent:
                                if (usageContent.Details is not null)
                                {
                                    finalUsage = usageContent.Details;
                                }
                                ContextTokenBreakdown? reconciled = Reconcile(
                                    breakdown,
                                    usageContent.Details);
                                bool reconciliationChanged = !ReferenceEquals(reconciled, breakdown);
                                breakdown = reconciled;
                                if (reconciliationChanged && breakdown is not null)
                                {
                                    yield return new ModelCallContextUpdate(purpose, modelCallId, breakdown);
                                }

                                yield return new ModelCallUsageUpdate(
                                    purpose,
                                    modelCallId,
                                    usageContent.Details);
                                break;
                        }
                    }
                }

                // Semantic updates are emitted first so provider commitment is recorded before any raw
                // response update can be projected to a client.
                yield return new ModelCallResponseUpdate(purpose, modelCallId, update);

                if (reportActivity)
                {
                    long observedMilliseconds =
                        (long)Stopwatch.GetElapsedTime(callStartedAt, updateObservedAt).TotalMilliseconds;

                    firstActivityMilliseconds ??= observedMilliseconds;

                    lastActivityReportedAt = updateObservedAt;

                    yield return new ModelCallProgressUpdate(purpose,
                        new ProviderCallProgress(modelCallId, ProviderCallPhase.Active, observedMilliseconds, firstActivityMilliseconds));
                }
            }

            elapsedMilliseconds = (long)Stopwatch.GetElapsedTime(callStartedAt).TotalMilliseconds;
        }
        finally
        {
            // Reached on every exit — normal completion, a provider fault, or the consumer
            // abandoning the enumerator — so a stream that observed usage before failing or being
            // disconnected is still accounted instead of silently losing reconciliation, prompt-cache
            // and delegated-usage telemetry for that call.
            // Protected stream accounting and telemetry share the complete numeric usage observed.
            finalUsage = protectedUsage ?? finalUsage;

            RecordReconciliationMetrics(breakdown, finalUsage, context);
            RecordPromptCacheMetrics(context, purpose, finalUsage);
            RecordDelegatedUsage(context, finalUsage);

            await CommitProtectedUsageAsync(context, protectedUsage).ConfigureAwait(false);
        }

        yield return new ModelCallProgressUpdate(purpose,
            new ProviderCallProgress(modelCallId, ProviderCallPhase.Completed, elapsedMilliseconds, firstActivityMilliseconds));
    }

    private void LogModelCallFailure(string modelCallId, ModelCallPurpose purpose, ModelCallContext? context, Exception exception)
    {
        if (_logger is null) return;

        int? status = InferenceProviderFailureMessage.TryGetHttpStatus(exception);

        if (status is not (>= 100 and <= 599))
        {
            status = null;

            Exception? current = exception;

            for (int depth = 0; current is not null && depth < 8; depth++, current = current.InnerException)
            {
                if (current is HttpRequestException { StatusCode: { } code } && (int)code is >= 100 and <= 599)
                {
                    status = (int)code;

                    break;
                }
            }
        }

        _logger.LogError(
            "Model call {ModelCallId} failed for purpose {Purpose}; provider {Provider}, model {Model}, HTTP {HttpStatus}; exception type {ExceptionType}.",
            modelCallId, purpose, LongRestProviderFailure.Label(context?.Provider.Name ?? "<unknown>"),
            LongRestProviderFailure.Label(context?.Model ?? "<unknown>"), status, exception.GetType().FullName);
    }

    private static Task CommitProtectedUsageAsync(ModelCallContext? context, UsageDetails? usage) =>
        context?.ProtectedBinding is MemoryDelegationProtection { UsageCommit: { } commit }
            ? commit.CommitAsync(usage) : Task.CompletedTask;

    private static Task<Result<MemoryDelegationEffect?>> AdmitProtectedAsync(ModelCallContext? context, CancellationToken ct) =>
        context?.ProtectedBinding switch
        {
            null => Task.FromResult(Result<MemoryDelegationEffect?>.Success(null)),
            MemoryDelegationProtection protection => AdmitAsync(protection, ct),
            _ => Task.FromResult(Result<MemoryDelegationEffect?>.Failure(new Error(ErrorCodes.MemoryDelegation.Unavailable, "Protected provider admission is unavailable."))),
        };

    private static async Task<Result<MemoryDelegationEffect?>> AdmitAsync(MemoryDelegationProtection protection, CancellationToken ct)
    {
        var admitted = await protection.AdmitAsync(ct).ConfigureAwait(false);

        return admitted.IsFailure ? admitted.Error : Result<MemoryDelegationEffect?>.Success(admitted.Value);
    }

    private PromptCacheDispatchPolicy.Scope? EnterPromptCacheDispatchScope(IChatClient client, IList<ChatMessage> messages,
        ChatOptions options, ModelCallContext? context, CancellationToken ct) =>
        context?.PromptCacheBinding is PromptCacheDispatchBinding binding
            ? binding.Prepared.Identity.DispatchPolicy?.Enter(() => ValidateDispatchAsync(client, messages, options, context, ct))
            : null;

    private async ValueTask<(bool HasUpdate, PromptCacheDispatchException? Refusal)> MoveNextProviderUpdateAsync(
        IAsyncEnumerator<ChatResponseUpdate> stream, IChatClient client, IList<ChatMessage> messages,
        ChatOptions options, ModelCallContext? context, CancellationToken ct, FailureObservation? observation)
    {
        // Scope each MoveNext, never a yielded consumer continuation. AsyncLocal isolates concurrent
        // requests sharing this lease, and disposal restores the caller even on cancellation/fault.
        using PromptCacheDispatchPolicy.Scope? scope = EnterPromptCacheDispatchScope(client, messages, options, context, ct);

        using var retrievalScope = EnterTapestryDispatchScope(context);

        try
        {
            InferenceWorkAttempt.ThrowIfDispatchCancelled(ct);

            if (observation is not null) observation.Stage = FailureOrigin.ModelInvocation;

            return (await stream.MoveNextAsync().ConfigureAwait(false), null);
        }
        catch (Exception refusal) when (ProviderWorkClientIdentity.Lookup(client)?.TryConsumeNoSend(refusal) == true)
        {
            return (false, new PromptCacheDispatchException(new Error(ErrorCodes.Hub.Error,
                "The configured local runtime route changed before transport."), ModelCallRetryDirective.None));
        }
        catch (PromptCacheDispatchException refusal)
        {
            return (false, refusal);
        }
        catch (AggregateException ex) when (retrievalScope.IsTerminalRefusal(ex) || scope?.IsTerminalRefusal(ex) == true)
        {
            return (false, retrievalScope.IsTerminalRefusal(ex) ? retrievalScope.Refusal : scope!.Refusal);
        }
        catch (Exception ex)
        {
            observation?.Capture(ex);

            throw;
        }
        finally
        {
            if (observation is not null) observation.Stage = FailureOrigin.LocalFinalization;
        }
    }

    private void RecordDelegatedUsage(
        ModelCallContext? context,
        UsageDetails? usage)
    {
        DelegatedManaTracker? tracker = SubagentExecutionAmbient.Tracker;

        if (tracker is null)
        {
            return;
        }

        decimal costUsd = 0m;

        if (usage is not null
            && context is not null
            && _settings is not null)
        {
            ModelPricingEntry pricing = _settings.CurrentValue
                .ResolvePricing()
                .ResolveForModel(context.Model);

            costUsd = CostCalculator.CalculateCost(
                usage.InputTokenCount ?? 0L,
                usage.OutputTokenCount ?? 0L,
                usage.CachedInputTokenCount ?? 0L,
                usage.ReasoningTokenCount ?? 0L,
                pricing);
        }

        tracker.RecordUsage(usage, costUsd);
    }

    private void RecordPromptCacheMetrics(
        ModelCallContext? context,
        ModelCallPurpose purpose,
        UsageDetails? usage)
    {
        if (context is null)
        {
            return;
        }

        PromptCachingProfile? profile = ProviderResolver.ResolvePromptCachingProfile(
            context.Provider,
            context.Model);
        PromptCachePlan? plan = context.PromptCachePlan;
        PromptCacheEligibility eligibility = plan?.Eligibility
            ?? profile?.ControlMode switch
            {
                PromptCachingControlMode.None => PromptCacheEligibility.NonCacheable,
                PromptCachingControlMode.Explicit => PromptCacheEligibility.NonCacheable,
                _ => PromptCacheEligibility.ProviderManaged,
            };
        PromptCacheNonEligibilityReason reason = plan?.NonEligibilityReason
            ?? profile?.ControlMode switch
            {
                PromptCachingControlMode.None => PromptCacheNonEligibilityReason.DisabledByProfile,
                PromptCachingControlMode.Explicit => PromptCacheNonEligibilityReason.InvalidPlan,
                PromptCachingControlMode.ProviderManaged => PromptCacheNonEligibilityReason.ProviderManaged,
                _ => PromptCacheNonEligibilityReason.ProfileAbsent,
            };
        TagList tags = new()
        {
            { "provider", context.Provider.Name },
            { "model", context.Model },
            { "purpose", purpose.ToString() },
            { "control_mode", profile?.ControlMode.ToString() ?? "Unknown" },
            { "eligibility", eligibility.ToString() },
            { "reason", reason.ToString() },
        };

        ArcanumMetrics.PromptCacheCallsTotal.Add(1, tags);

        ModelPricingEntry? pricing =
            _settings?.CurrentValue.ResolvePricing().ResolveForModel(context.Model);

        if (pricing is not null
            && plan is { Eligibility: PromptCacheEligibility.Eligible }
            && CostCalculator.CalculatePromptCacheSavings(
                plan.EligiblePrefixTokenEstimate,
                pricing) is > 0m and var potentialSavings)
        {
            ArcanumMetrics.PromptCachePotentialSavingsUsdTotal.Add(
                (double)potentialSavings,
                tags);
        }

        bool reportsCachedInput = profile?.ReportsCachedInputUsage == true;
        long cachedTokens = Math.Max(0L, usage?.CachedInputTokenCount ?? 0L);

        if (!reportsCachedInput || cachedTokens <= 0)
        {
            return;
        }

        ArcanumMetrics.PromptCacheTokensTotal.Add(cachedTokens, tags);
        ArcanumMetrics.PromptCacheHitsTotal.Add(1, tags);

        if (pricing is not null
            && CostCalculator.CalculatePromptCacheSavings(
                cachedTokens,
                pricing) is > 0m and var actualSavings)
        {
            ArcanumMetrics.PromptCacheActualSavingsUsdTotal.Add(
                (double)actualSavings,
                tags);
        }
    }

    private static ModelCallContext? SuppressSensitiveCachePlan(ModelCallContext? context) =>
        context is { Sensitivity: not ContentSensitivity.None, PromptCachePlan: not null }
            ? context with { PromptCachePlan = null } : context;

    private async ValueTask<(Error Error, ModelCallRetryDirective RetryDirective)?> ValidateDispatchAsync(IChatClient client, IList<ChatMessage> messages,
        ChatOptions options, ModelCallContext? context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (context?.GuildBinding is not null and not GuildProviderCallBinding
            || context?.GuildBinding is GuildProviderCallBinding guild && !guild.Matches(context)
            || RetroDownfall.Arcanum.Infrastructure.Guild.GuildMemoryAccess.IsGuildInvocation
                && context?.GuildBinding is not GuildProviderCallBinding)
            return (new Error(ErrorCodes.Guild.AuthorityUnavailable,
                "Guild provider calls require an explicit live host binding."), ModelCallRetryDirective.None);

        Result retrieval = await ValidateTapestryRetrievalAsync(context, ct).ConfigureAwait(false);

        if (retrieval.IsFailure) return (retrieval.Error, ModelCallRetryDirective.None);

        if (context?.PromptCacheBinding is null)
        {
            return null;
        }

        Result<PromptCacheDispatchStatus> validation = _promptCacheDispatchValidator is null
            ? Result<PromptCacheDispatchStatus>.Success(PromptCacheDispatchStatus.ReplanRequired)
            : await _promptCacheDispatchValidator.ValidateAsync(client, messages, options, context, ct).ConfigureAwait(false);

        if (validation.IsFailure)
        {
            return (validation.Error, ModelCallRetryDirective.None);
        }

        if (validation.Value == PromptCacheDispatchStatus.OptimizationUnavailable)
        {
            return (new Error(ErrorCodes.Hub.InvalidAdmission,
                "Optional cache proof is unavailable; admit the ordinary payload before dispatch."),
                ModelCallRetryDirective.OrdinaryPromptCacheFallback);
        }

        return validation.Value == PromptCacheDispatchStatus.Current ? null : (new Error(
            ErrorCodes.Hub.InvalidAdmission,
            "The provider payload or its authority changed after materialization; replan before dispatch."), ModelCallRetryDirective.None);
    }

    private static Error? ValidatePromptCachePlan(
        IList<ChatMessage> messages,
        ModelCallContext? context)
    {
        if (context?.PromptCachePlan is not { } plan
            || plan.Eligibility != PromptCacheEligibility.Eligible)
        {
            return null;
        }

        PromptCachingProfile? profile = ProviderResolver.ResolvePromptCachingProfile(
            context.Provider,
            context.Model);
        bool validTarget = string.Equals(
                plan.Provider,
                context.Provider.Name,
                StringComparison.Ordinal)
            && string.Equals(plan.Model, context.Model, StringComparison.Ordinal)
            && profile is
            {
                ControlMode: PromptCachingControlMode.Explicit,
                WireDialect: PromptCachingWireDialect.OpenAiPromptCacheRetention,
            }
            && plan.Retention == profile.Retention
            && (!profile.EmitCacheKey || !string.IsNullOrEmpty(plan.CacheKey));

        if (validTarget)
        {
            foreach (PromptCacheBoundary boundary in plan.Boundaries)
            {
                if (boundary.MessageIndex < 0
                    || boundary.MessageIndex >= messages.Count
                    || boundary.SegmentIndex < 0
                    || messages[boundary.MessageIndex].Role != ChatRole.System)
                {
                    validTarget = false;
                    break;
                }
            }
        }

        return validTarget
            ? null
            : new Error(
                ErrorCodes.Hub.InvalidAdmission,
                "The prompt-cache plan does not match the selected provider payload.");
    }

    private static ProviderCallPayload CreateProviderCallPayload(
        IList<ChatMessage> messages,
        ChatOptions options,
        ModelCallContext? context)
    {
        if (context?.PromptCachePlan is not
            {
                Eligibility: PromptCacheEligibility.Eligible,
            } plan)
        {
            return new ProviderCallPayload(messages, options);
        }

        PromptCachingProfile profile = ProviderResolver.ResolvePromptCachingProfile(
                context.Provider,
                context.Model)
            ?? throw new InvalidOperationException(
                "An eligible prompt-cache plan requires a resolved provider/model profile.");
        List<ChatMessage> providerMessages = new(messages.Count);

        foreach (ChatMessage message in messages)
        {
            providerMessages.Add(message.Clone());
        }

        ChatOptions providerOptions = options.Clone();

        PromptCachingChatOptionsAdapter.Apply(providerOptions, profile, plan);

        return new ProviderCallPayload(providerMessages, providerOptions);
    }

    private ContextTokenBreakdown? EstimateAndRecord(
        IList<ChatMessage> messages,
        ChatOptions options,
        ModelCallContext? context)
    {
        if (context is null)
        {
            if (_allowUnaccountedCompatibilityCalls)
            {
                return null;
            }

            throw new InvalidOperationException(
                "A model-call context is required for provider-call admission.");
        }

        IReadOnlyList<ChatMessage> messageList = messages as IReadOnlyList<ChatMessage>
            ?? [.. messages];
        if (context.PrecomputedBreakdown is { } precomputed)
        {
            RecordEstimatedInput(precomputed, context);
            return precomputed;
        }

        if (_tokenEstimator is null)
        {
            throw new InvalidOperationException(
                "A model token estimator is required when a model-call context is supplied.");
        }

        ContextTokenBreakdown breakdown = _tokenEstimator.EstimateContext(
            new ModelTokenizationRequest(
                context.Provider,
                context.Model,
                messageList,
                options,
                context.ReservedAnswerTokens,
                context.ReservedReasoningTokens,
                context.SystemPromptAttribution));
        RecordEstimatedInput(breakdown, context);
        return breakdown;
    }

    private Error? ValidatePrecomputedBreakdown(
        IList<ChatMessage> messages,
        ChatOptions options,
        ModelCallContext? context)
    {
        if (context?.PrecomputedBreakdown is not { } precomputed)
        {
            return null;
        }

        if (_tokenEstimator is null)
        {
            return new Error(
                ErrorCodes.Hub.InvalidAdmission,
                "The precomputed context breakdown cannot be validated.");
        }

        IReadOnlyList<ChatMessage> messageList = messages as IReadOnlyList<ChatMessage>
            ?? [.. messages];
        int expectedAnswer = Math.Max(0, context.ReservedAnswerTokens);
        int expectedReasoning = Math.Max(0, context.ReservedReasoningTokens);
        int expectedReserved = ContextTokenBreakdown.SaturatingInt(
            (long)expectedAnswer + expectedReasoning);
        bool valid = string.Equals(
                precomputed.Provider,
                context.Provider.Name,
                StringComparison.Ordinal)
            && string.Equals(precomputed.Model, context.Model, StringComparison.Ordinal)
            && precomputed.ReservedTokens == expectedReserved
            && precomputed.ReservedAnswerTokens == expectedAnswer
            && precomputed.ReservedReasoningTokens == expectedReasoning
            && precomputed.Profile == _tokenEstimator.ResolveEffectiveProfile(new ModelTokenizationRequest(
                context.Provider, context.Model, messageList, options, expectedAnswer, expectedReasoning))
            && precomputed.InputTokens >= 0
            && precomputed.TotalTokens == ContextTokenBreakdown.SaturatingInt(
                (long)precomputed.InputTokens + precomputed.ReservedTokens)
            && precomputed.PayloadFingerprint.Length > 0
            && string.Equals(
                precomputed.PayloadFingerprint,
                ModelCallPayloadFingerprint.Compute(messageList, options),
                StringComparison.Ordinal);

        return valid
            ? null
            : new Error(
                ErrorCodes.Hub.InvalidAdmission,
                "The provider payload changed after context admission; refusing the stale breakdown.");
    }

    private static void RecordEstimatedInput(
        ContextTokenBreakdown breakdown,
        ModelCallContext context) =>
        ArcanumMetrics.EstimatedInputTokens.Record(
            breakdown.InputTokens,
            new KeyValuePair<string, object?>("provider", context.Provider.Name),
            new KeyValuePair<string, object?>("model", context.Model));

    private static Result CheckAdmission(
        ContextTokenBreakdown? breakdown,
        ModelCallContext? context)
    {
        if (breakdown is null || context is null)
        {
            return Result.Success();
        }

        Result admission = TurnContextGuards.CheckContextBudget(
            breakdown,
            context.Provider.ContextWindowLimit);
        if (admission.IsSuccess)
        {
            return admission;
        }

        ArcanumMetrics.ContextBudgetRejectionsTotal.Add(
            1,
            new KeyValuePair<string, object?>("provider", context.Provider.Name),
            new KeyValuePair<string, object?>("model", context.Model));
        return admission;
    }

    private static ContextTokenBreakdown? ReconcileAndRecord(
        ContextTokenBreakdown? breakdown,
        UsageDetails? usage,
        ModelCallContext? context)
    {
        ContextTokenBreakdown? reconciled = Reconcile(breakdown, usage);
        RecordReconciliationMetrics(reconciled, usage, context);
        return reconciled;
    }

    private static ContextTokenBreakdown? Reconcile(
        ContextTokenBreakdown? breakdown,
        UsageDetails? usage)
    {
        if (breakdown is null || usage?.InputTokenCount is not long reported)
        {
            return breakdown;
        }

        return breakdown.ReconcileProviderReportedInput(reported);
    }

    private static void RecordReconciliationMetrics(
        ContextTokenBreakdown? reconciled,
        UsageDetails? usage,
        ModelCallContext? context)
    {
        if (reconciled is null || usage?.InputTokenCount is null || context is null)
        {
            return;
        }

        KeyValuePair<string, object?> providerTag = new("provider", context.Provider.Name);
        KeyValuePair<string, object?> modelTag = new("model", context.Model);
        if (reconciled.ProviderReportedInputTokens is long reported && reported >= 0)
        {
            ArcanumMetrics.ProviderReportedInputTokens.Record(
                reported,
                providerTag,
                modelTag);
        }

        long variance = reconciled.EstimationVarianceTokens ?? 0;
        ArcanumMetrics.InputTokenEstimationVariance.Record(
            variance == long.MinValue ? long.MaxValue : Math.Abs(variance),
            providerTag,
            modelTag,
            new KeyValuePair<string, object?>(
                "direction",
                reconciled.ProviderReportedInputValid == false
                    ? "inconsistent"
                    : variance > 0
                        ? "underestimated"
                        : variance < 0
                            ? "overestimated"
                            : "exact"));
    }

    private static ModelCallReasoningResult ExtractReasoning(
        ChatResponse response,
        ReasoningOutputMode? requestedOutput,
        ReasoningOutputMode effectiveOutput)
    {
        ModelCallReasoningAccumulator segments = new();
        bool hasProviderContent = false;
        bool hasProtectedData = false;

        foreach (ChatMessage message in response.Messages)
        {
            foreach (AIContent content in message.Contents)
            {
                if (content is not TextReasoningContent reasoning)
                {
                    continue;
                }

                hasProviderContent = true;
                bool segmentHasProtectedData = !string.IsNullOrEmpty(reasoning.ProtectedData);
                hasProtectedData |= segmentHasProtectedData;
                string visibleText = effectiveOutput == ReasoningOutputMode.None
                    ? string.Empty
                    : reasoning.Text ?? string.Empty;

                if (visibleText.Length > 0 || segmentHasProtectedData)
                {
                    segments.Append(
                        visibleText,
                        requestedOutput,
                        effectiveOutput,
                        segmentHasProtectedData);
                }
            }
        }

        return new ModelCallReasoningResult(
            segments.Materialize(),
            requestedOutput,
            effectiveOutput,
            hasProviderContent,
            hasProtectedData);
    }

    private static (ReasoningOutputMode? Requested, ReasoningOutputMode Effective) ResolveReasoningOutput(
        ChatOptions options,
        ModelCallPurpose purpose)
    {
        ReasoningOutputMode? requested = options.Reasoning?.Output switch
        {
            null => null,
            ReasoningOutput.None => ReasoningOutputMode.None,
            ReasoningOutput.Summary => ReasoningOutputMode.Summary,
            ReasoningOutput.Full => ReasoningOutputMode.Full,
            _ => throw new ArgumentOutOfRangeException(
                nameof(options),
                options.Reasoning.Output,
                "Unknown reasoning output mode."),
        };

        bool clientFacing = purpose is ModelCallPurpose.MainInference
            or ModelCallPurpose.ToolContinuation
            or ModelCallPurpose.ToolCompatibilityRetry
            or ModelCallPurpose.StructuredOutputRetry;

        ReasoningOutputMode effective = clientFacing
            ? requested switch
            {
                ReasoningOutputMode.None => ReasoningOutputMode.None,
                ReasoningOutputMode.Summary => ReasoningOutputMode.Summary,
                ReasoningOutputMode.Full or null => ReasoningOutputMode.Full,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(options),
                    requested,
                    "Unknown reasoning output mode."),
            }
            : ReasoningOutputMode.None;

        return (requested, effective);
    }

    private readonly record struct ProviderCallPayload(
        IList<ChatMessage> Messages,
        ChatOptions Options);

    private TapestryRetrievalDispatchPolicy.Scope EnterTapestryDispatchScope(ModelCallContext? context) =>
        TapestryRetrievalDispatchPolicy.Enter((provider, model, token) =>
            context?.TapestryObservation is not null && (provider != context.Provider.Name || model != context.Model)
                ? Task.FromResult(TapestryInvocationValidator.Refused())
                : ValidateTapestryRetrievalAsync(context, token));

    private Task<Result> ValidateTapestryRetrievalAsync(ModelCallContext? context, CancellationToken token)
    {
        if (context?.TapestryObservation is null) return Task.FromResult(Result.Success());

        token.ThrowIfCancellationRequested();

        return context.TapestryObservation is TapestryRetrievalObservation observation && _tapestryInvocationValidator is not null
            ? _tapestryInvocationValidator.ValidateAsync(observation, token)
            : Task.FromResult(TapestryInvocationValidator.Refused());
    }

    private Task<Result> ValidateTapestryAsync(ModelCallContext? context, CancellationToken cancellationToken)
    {
        if (TapestryBuildContext.Current is null) return Task.FromResult(Result.Success());

        cancellationToken.ThrowIfCancellationRequested();

        return context is not null && _tapestryValidator is not null
            ? _tapestryValidator.ValidateAsync(context.Provider.Name, context.Model, false, cancellationToken)
            : Task.FromResult(Result.Failure(new Error(ErrorCodes.Hub.InvalidAdmission,
                "The Tapestry summary has no current source and model proof.")));
    }
}
