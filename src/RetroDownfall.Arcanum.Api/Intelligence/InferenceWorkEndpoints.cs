using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using RetroDownfall.Arcanum.Api.Primitives;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Api.Streaming;
using RetroDownfall.Arcanum.Api.Tower;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Data;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal static class InferenceWorkEndpoints
{
    internal static readonly Error Stopped =
        new(ErrorCodes.Hub.InferenceStopped, "The inference was stopped by the operator.");

    internal static readonly Error NotFound =
        new(ErrorCodes.Hub.InferenceWorkNotFound, "No inference work matches that identifier.");

    internal static void MapInferenceWorkEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/intelligence/work", (InferenceWorkRegistry work, HttpContext context) =>
            Results.Json(
                ApiResponse<InferenceWorkStatusDto[]>.FromResult(
                    Result<InferenceWorkStatusDto[]>.Success(work.ListActive()), TraceId(context)),
                ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDtoArray))
            .WithName("ListInferenceWork");

        group.MapGet("/intelligence/work/{id:guid}", (Guid id, InferenceWorkRegistry work, HttpContext context) =>
            Status(context, work.Get(id)))
            .WithName("GetInferenceWork");

        group.MapPost("/intelligence/work/{id:guid}/stop", (Guid id, InferenceWorkRegistry work, HttpContext context) =>
            Status(context, work.Stop(id)))
            .WithName("StopInferenceWork");

        group.MapInferenceWorkMessages();
    }

    internal static async Task<InferenceWorkRegistry.Work> BeginAsync(
        HttpContext context, InferenceWorkRegistry registry, PingRequest request, bool supportsMessages = true)
    {
        var services = context.RequestServices;

        MetamagicSelection? selected = null;

        if (!request.ForwardClientTools && !InferenceContextBuilder.HasStatelessMessages(request)
            && services.GetService<MetamagicStore>() is { } store
            && await store.SelectionAsync(context.RequestAborted).ConfigureAwait(false) is { } publication)
        {
            if (publication.SelectedLocal is { } local)
            {
                var scopes = services.GetRequiredService<IServiceScopeFactory>();

                async Task<bool> StillSelected(CancellationToken ct)
                {
                    await using var scope = scopes.CreateAsyncScope();

                    var owner = scope.ServiceProvider.GetRequiredService<MetamagicStore>();

                    return await owner.SelectionAsync(ct).ConfigureAwait(false) == publication;
                }

                // Preparation can populate SessionId. Remember the original request only
                // for the built-in graph, without changing the operator's authority.
                selected = new(local, request.WorkingDirectory, recheck: StillSelected)
                {
                    LocalFirstTurn = request.SessionId is null,
                };
            }
            else if (request.SessionId is not null && publication.Active is { } id
                && await store.PinAsync(id, context.RequestAborted).ConfigureAwait(false) is { } binding
                && MetamagicVerifier.Resolve(binding) is { } harness)
            {
                var scopes = services.GetRequiredService<IServiceScopeFactory>();

                async Task<bool> Recheck(CancellationToken ct)
                {
                    await using var scope = scopes.CreateAsyncScope();

                    var owner = scope.ServiceProvider.GetRequiredService<MetamagicStore>();

                    return await owner.PinAsync(binding.Id, ct).ConfigureAwait(false) == binding;
                }

                selected = new(harness, request.WorkingDirectory, binding: binding, recheck: Recheck);
            }
        }

        return Begin(context, registry, request, supportsMessages, selected);
    }

    internal static InferenceWorkRegistry.Work Begin(
        HttpContext context, InferenceWorkRegistry registry, PingRequest request, bool supportsMessages = true,
        MetamagicSelection? selected = null)
    {
        StringValues submission = context.Request.Headers[ArcanumApiHeaders.InferenceSubmissionId];

        Guid? submissionId = submission.Count == 1 && Guid.TryParseExact(submission[0], "D", out Guid id) && id != Guid.Empty
            ? id : null;

        InferenceWorkRegistry.Work work = registry.Begin(request, supportsMessages, submissionId, selected);

        context.Features.Set(work);

        context.Response.Headers[ArcanumApiHeaders.InferenceWorkId] = work.Id.ToString("D");

        if (!TurnIdempotencyAmbient.OwnershipLostToken.CanBeCanceled)
        {
            context.Response.OnCompleted(async () =>
            {
                bool inboxSettled = false;

                try
                {
                    inboxSettled = await InferenceWorkMessages.SettleInboxAsync(work, context).ConfigureAwait(false);
                }
                finally
                {
                    await work.SettleAsync(inboxSettled).ConfigureAwait(false);
                }
            });
        }

        return work;
    }

    internal static CancellationTokenSource LinkPreparation(
        HttpContext context, InferenceWorkRegistry.Work work, CancellationToken requestCancellation) =>
        CancellationTokenSource.CreateLinkedTokenSource(
            requestCancellation,
            work.StopToken,
            TurnIdempotencyAmbient.OwnershipLostToken,
            context.RequestServices.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None);

    internal static async Task<IResult> ExecuteBufferedAsync(
        HttpContext context, InferenceWorkRegistry registry, PingRequest submission,
        IArcanumIntelligenceProvider intelligence, CancellationToken cancellationToken,
        Func<CancellationToken, Task<(Result<CanonicalPingTurn> Turn, int? RefusalStatus)>> prepare,
        InferenceAuditContext? audit = null)
    {
        InferenceWorkRegistry.Work work = await BeginAsync(context, registry, submission, supportsMessages: false).ConfigureAwait(false);

        using CancellationTokenSource execution = LinkPreparation(context, work, cancellationToken);

        Result<PromptTurnResult> turn;

        int? refusalStatus = null;

        try
        {
            (Result<CanonicalPingTurn> resolved, refusalStatus) = await prepare(execution.Token).ConfigureAwait(false);

            work.StopToken.ThrowIfCancellationRequested();

            execution.Token.ThrowIfCancellationRequested();

            if (resolved.IsFailure)
            {
                turn = resolved.Error;
            }
            else
            {
                CanonicalPingTurn canonical = resolved.Value;

                work.MarkRunning(canonical.Request);

                await using InferenceWorkAttempt attempt = work.BeginAttempt(null, execution.Token);

                using IDisposable active = attempt.Enter();

                turn = await intelligence.ExecutePromptAsync(canonical.Request,
                    ArcanumInvocationContexts.ForTurn(context, canonical.Request, canonical.Campaign), attempt.Token, audit)
                    .ConfigureAwait(false);
            }

            work.SealOutcome(turn.IsSuccess ? "completed" : "failed");

            work.StopToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || work.StopToken.IsCancellationRequested)
        {
            // Seal an ordinary failure against Stop under the registry gate. If Stop won before
            // teardown faulted, the original request and keyed replay both report that outcome.
            if (exception is not OperationCanceledException) work.SealOutcome("failed");

            if (!work.StopToken.IsCancellationRequested) throw;

            turn = StopError(context);

            refusalStatus = null;
        }

        Result<PromptResponseDto> result = turn.IsFailure ? turn.Error : PromptResponseDto.From(turn.Value);

        return Results.Json(ApiResponse<PromptResponseDto>.FromResult(result, TraceId(context)),
            ArcanumJsonContext.Default.ApiResponsePromptResponseDto,
            statusCode: result.IsSuccess ? StatusCodes.Status200OK : refusalStatus ?? ArcanumErrorMapper.ResolveStatusCode(result.Error.Code));
    }

    internal static async Task ExecuteAuthoredStreamAsync(
        HttpContext context, InferenceWorkRegistry registry, PingRequest submission,
        IArcanumIntelligenceProvider intelligence,
        Func<CancellationToken, Task<(Result<CanonicalPingTurn> Turn, int? RefusalStatus)>> prepare)
    {
        InferenceWorkRegistry.Work work = await BeginAsync(context, registry, submission, supportsMessages: false).ConfigureAwait(false);

        Result<CanonicalPingTurn> resolved;

        using (CancellationTokenSource preparation = LinkPreparation(context, work, context.RequestAborted))
        {
            try
            {
                int? refusalStatus;

                (resolved, refusalStatus) = await prepare(preparation.Token).ConfigureAwait(false);

                work.StopToken.ThrowIfCancellationRequested();

                preparation.Token.ThrowIfCancellationRequested();

                if (resolved.IsFailure)
                {
                    work.SealOutcome("failed");

                    work.StopToken.ThrowIfCancellationRequested();

                    context.Response.StatusCode = refusalStatus ?? ArcanumErrorMapper.ResolveStatusCode(resolved.Error.Code);

                    await context.Response.WriteAsJsonAsync(
                        ApiResponse<string>.FromResult(Result<string>.Failure(resolved.Error), TraceId(context)),
                        ArcanumJsonContext.Default.ApiResponseString,
                        cancellationToken: context.RequestAborted).ConfigureAwait(false);

                    return;
                }
            }
            catch (OperationCanceledException) when (work.StopToken.IsCancellationRequested)
            {
                await WriteStoppedAsync(context).ConfigureAwait(false);

                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                work.SealOutcome("failed");

                if (!work.StopToken.IsCancellationRequested) throw;

                await WriteStoppedAsync(context).ConfigureAwait(false);

                return;
            }
        }

        CanonicalPingTurn canonical = resolved.Value;

        work.MarkRunning(canonical.Request);

        await InferenceExecuteWriter.WriteStreamAsync(
            context, intelligence, canonical.Request, context.RequestAborted, campaign: canonical.Campaign).ConfigureAwait(false);
    }

    internal static async Task WriteStoppedAsync(HttpContext context)
    {
        if (context.Features.Get<InferenceWorkRegistry.Work>() is { } work)
        {
            await InferenceWorkMessages.SettleInboxAsync(work, context).ConfigureAwait(false);
        }

        CancellationToken client = context.RequestAborted;

        if (client.IsCancellationRequested)
        {
            return;
        }

        try
        {
            if (context.Response.HasStarted)
            {
                Error error = StopError(context);

                await InferenceExecuteWriter.WritePreflightEventAsync(
                    context, new IntelligenceEvent(IntelligenceEventType.Error, error.Message, error.Code), client)
                    .ConfigureAwait(false);

                return;
            }

            context.Response.StatusCode = StatusCodes.Status409Conflict;

            await context.Response.WriteAsJsonAsync(
                StoppedResponse(context),
                ArcanumJsonContext.Default.ApiResponseString,
                cancellationToken: client).ConfigureAwait(false);
        }
        catch (Exception exception) when (ClientDisconnect.IsClientDisconnect(exception, context))
        {
        }
    }

    internal static ApiResponse<string> StoppedResponse(HttpContext context) =>
        ApiResponse<string>.FromResult(Result<string>.Failure(StopError(context)), TraceId(context));

    private static Error StopError(HttpContext context) =>
        context.Features.Get<InferenceWorkRegistry.Work>()?.DescribeStop() is { } message
            ? Stopped with { Message = message } : Stopped;

    internal static ApiResponse<string> SteeredResponse(HttpContext context) =>
        ApiResponse<string>.FromResult(Result<string>.Failure(
            new Error(ErrorCodes.Hub.InferenceWorkSteered, "This request accepted a correction. Open its Session or message receipts to inspect the work.")),
            TraceId(context));

    private static IResult Status(HttpContext context, InferenceWorkStatusDto? status)
    {
        Result<InferenceWorkStatusDto> result = status is not null
            ? Result<InferenceWorkStatusDto>.Success(status)
            : Result<InferenceWorkStatusDto>.Failure(
                NotFound);

        return Results.Json(
            ApiResponse<InferenceWorkStatusDto>.FromResult(result, TraceId(context)),
            ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto,
            statusCode: status is not null ? StatusCodes.Status200OK : StatusCodes.Status404NotFound);
    }

    private static string TraceId(HttpContext context) => Activity.Current?.Id ?? context.TraceIdentifier;
}
