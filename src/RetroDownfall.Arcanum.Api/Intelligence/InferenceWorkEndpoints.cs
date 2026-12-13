using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Api.Streaming;
using RetroDownfall.Arcanum.Api.Tower;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal static class InferenceWorkEndpoints
{
    internal static readonly Error Stopped =
        new(ErrorCodes.Hub.InferenceStopped, "The inference was stopped by the operator.");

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
    }

    internal static InferenceWorkRegistry.Work Begin(HttpContext context, InferenceWorkRegistry registry)
    {
        InferenceWorkRegistry.Work work = registry.Begin();

        context.Features.Set(work);

        context.Response.Headers[ArcanumApiHeaders.InferenceWorkId] = work.Id.ToString("D");

        if (!TurnIdempotencyAmbient.OwnershipLostToken.CanBeCanceled)
        {
            context.Response.OnCompleted(work.SettleAsync);
        }

        return work;
    }

    internal static async Task WriteStoppedAsync(HttpContext context)
    {
        CancellationToken client = context.RequestAborted;

        if (client.IsCancellationRequested)
        {
            return;
        }

        try
        {
            if (context.Response.HasStarted)
            {
                await InferenceExecuteWriter.WritePreflightEventAsync(
                    context, new IntelligenceEvent(IntelligenceEventType.Error, Stopped.Message, Stopped.Code), client)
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
        ApiResponse<string>.FromResult(Result<string>.Failure(Stopped), TraceId(context));

    private static IResult Status(HttpContext context, InferenceWorkStatusDto? status)
    {
        Result<InferenceWorkStatusDto> result = status is not null
            ? Result<InferenceWorkStatusDto>.Success(status)
            : Result<InferenceWorkStatusDto>.Failure(
                new Error(ErrorCodes.Hub.InferenceWorkNotFound, "No inference work matches that identifier."));

        return Results.Json(
            ApiResponse<InferenceWorkStatusDto>.FromResult(result, TraceId(context)),
            ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto,
            statusCode: status is not null ? StatusCodes.Status200OK : StatusCodes.Status404NotFound);
    }

    private static string TraceId(HttpContext context) => Activity.Current?.Id ?? context.TraceIdentifier;
}
