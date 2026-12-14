using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal static class InferenceWorkDraftRecoveryEndpoints
{
    internal static void MapInferenceWorkDraftRecovery(this RouteGroupBuilder routes)
    {
        routes.MapGet("/intelligence/work/{id:guid}/messages/{messageId:guid}/draft", ReadDraftAsync)
            .WithName("GetInferenceWorkMessageDraft");
    }

    private static async Task<IResult> ReadDraftAsync(
        Guid id,
        Guid messageId,
        ISessionInputStore store,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        CovenantRequestFeatures.MarkProtectedResponse(context);

        Result<StoredSessionInput?> found = await store.FindAsync(id, messageId, cancellationToken).ConfigureAwait(false);

        Result<InferenceWorkMessageDraftDto> result = found.IsFailure
            ? Result<InferenceWorkMessageDraftDto>.Failure(found.Error)
            : found.Value switch
            {
                {
                    Receipt.State: InferenceWorkMessageStates.Held
                        or InferenceWorkMessageStates.Interrupted
                        or InferenceWorkMessageStates.Failed,
                    Payload: { } payload,
                } input => new InferenceWorkMessageDraftDto(input.Receipt, payload),

                null => new Error(ErrorCodes.Hub.InferenceWorkNotFound, "No receipt matches that work and message ID."),

                _ => new Error(ErrorCodes.Hub.InferenceWorkDraftUnavailable, "This work message has no recoverable draft."),
            };

        int statusCode = result.IsSuccess ? StatusCodes.Status200OK : result.Error.Code switch
        {
            ErrorCodes.Hub.InferenceWorkNotFound => StatusCodes.Status404NotFound,
            ErrorCodes.Hub.InferenceWorkDraftUnavailable => StatusCodes.Status409Conflict,
            _ => Primitives.ArcanumErrorMapper.ResolveStatusCode(result.Error.Code),
        };

        return Results.Json(
            ApiResponse<InferenceWorkMessageDraftDto>.FromResult(result, Activity.Current?.Id ?? context.TraceIdentifier),
            ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageDraftDto,
            statusCode: statusCode);
    }
}
