using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal static class InferenceWorkMessages
{
    internal static void MapInferenceWorkMessages(this RouteGroupBuilder routes)
    {
        routes.MapPost("/intelligence/work/{id:guid}/messages", AcceptAsync)
            .WithLargeRequestBody()
            .WithName("AcceptInferenceWorkMessage");

        routes.MapGet("/intelligence/work/{id:guid}/messages/{messageId:guid}", ReadAsync)
            .WithName("GetInferenceWorkMessage");

        routes.MapGet("/intelligence/work/{id:guid}/messages", ListAsync)
            .WithName("ListInferenceWorkMessages");

        routes.MapInferenceWorkDraftRecovery();
    }

    private static async Task<IResult> AcceptAsync(
        Guid id, InferenceWorkMessageRequest? body, InferenceWorkRegistry registry,
        ISessionInputStore store, InferenceWorkMessagePreparation preparation, HttpContext context, CancellationToken ct)
    {
        if (body is null || body.MessageId == Guid.Empty || body.Input is null)
        {
            return MessageResult(context, new Error(ErrorCodes.Hub.InferenceWorkInputInvalid, "A message ID and input are required."));
        }

        CovenantDigest digest = new(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            body.Input, ArcanumJsonContext.Default.PingRequest)));

        if (registry.Find(id) is not { } work)
        {
            Result<InferenceWorkMessageReceiptDto?> retained = await store.ReplayAsync(id, body.MessageId, digest, ct).ConfigureAwait(false);

            if (retained.IsFailure || retained.Value is not null) return MessageResult(context, ReadReplay(retained));

            Result<IReadOnlyList<InferenceWorkMessageReceiptDto>> known = await store.ListStatusAsync(id, ct).ConfigureAwait(false);

            return MessageResult(context, known.IsFailure ? known.Error
                : known.Value.Count == 0 ? InferenceWorkEndpoints.NotFound : Closed());
        }

        using IDisposable order = await work.EnterMessageOrderAsync(ct).ConfigureAwait(false);

        Result<InferenceWorkMessageReceiptDto?> replay = await store.ReplayAsync(id, body.MessageId, digest, ct).ConfigureAwait(false);

        if (replay.IsFailure || replay.Value is not null)
        {
            return MessageResult(context, ReadReplay(replay));
        }

        if (!work.CanAcceptInput)
        {
            return MessageResult(context, Closed());
        }

        Guid? sessionId = work.SessionId;

        Result<SessionInputPayload> frozen = await preparation.FreezeAsync(work.Request, sessionId, body.Input, ct).ConfigureAwait(false);

        if (frozen.IsFailure)
        {
            return MessageResult(context, frozen.Error);
        }

        // This check under the work gate orders admission against Stop. The message lease stays
        // held through the durable disposition, including when the acknowledgement socket goes away.
        if (!work.CanAcceptInput) return MessageResult(context, Closed());
        SessionInputTarget target = new(id, sessionId);

        if (sessionId is not null)
        {
            Result bind = await store.BindAsync(target, CancellationToken.None).ConfigureAwait(false);

            if (bind.IsFailure) return MessageResult(context, bind.Error);
        }

        Result<InferenceWorkMessageReceiptDto> accepted = await store.AcceptAsync(
            target, body.MessageId, digest, frozen.Value, CancellationToken.None).ConfigureAwait(false);

        if (accepted.IsSuccess) work.NotePendingInput();

        return MessageResult(context, accepted);
    }

    private static async Task<IResult> ReadAsync(Guid id, Guid messageId, ISessionInputStore store, HttpContext context, CancellationToken ct)
    {
        Result<InferenceWorkMessageReceiptDto?> result = await store.ReadStatusAsync(id, messageId, ct).ConfigureAwait(false);

        return MessageResult(context, result.IsFailure
            ? result.Error
            : result.Value is { } receipt
                ? Result<InferenceWorkMessageReceiptDto>.Success(receipt)
                : new Error(ErrorCodes.Hub.InferenceWorkNotFound, "No receipt matches that work and message ID."));
    }

    private static async Task<IResult> ListAsync(
        Guid id, InferenceWorkRegistry registry, ISessionInputStore store, HttpContext context, CancellationToken ct)
    {
        Result<IReadOnlyList<InferenceWorkMessageReceiptDto>> list = await store.ListStatusAsync(id, ct).ConfigureAwait(false);

        Result<InferenceWorkMessageReceiptDto[]> result = list.IsFailure ? list.Error
            : list.Value.Count == 0 && registry.Find(id) is null ? InferenceWorkEndpoints.NotFound
            : list.Value.ToArray();

        return Results.Json(ApiResponse<InferenceWorkMessageReceiptDto[]>.FromResult(result, TraceId(context)),
            ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageReceiptDtoArray,
            statusCode: result.IsSuccess ? StatusCodes.Status200OK : ResolveStatus(result.Error));
    }

    internal static async Task<bool> SettleInboxAsync(InferenceWorkRegistry.Work work, HttpContext context)
    {
        // Close admission first. A write already admitted under the work gate can report its
        // durable outcome while finalization waits for the message-order lease.
        work.CloseInputAdmission("interrupted");

        using IDisposable order = await work.EnterMessageOrderAsync(CancellationToken.None).ConfigureAwait(false);

        if (work.InboxSettlementConfirmed || !work.HadInput) return true;

        try
        {
            if (context.RequestServices.GetService<ISessionInputStore>() is not { } store) return false;

            bool stopRequested = work.StopToken.IsCancellationRequested;

            Result<IReadOnlyList<InferenceWorkMessageReceiptDto>> result = stopRequested
                ? await store.HoldPendingAsync(work.Id, CancellationToken.None).ConfigureAwait(false)
                : await store.InterruptPendingAsync(work.Id, CancellationToken.None).ConfigureAwait(false);

            if (result.IsSuccess)
            {
                if (stopRequested && result.Value.Any(static receipt => receipt.State == InferenceWorkMessageStates.Held))
                {
                    work.MarkCorrectionHeld();
                }

                // The response writer can settle the inbox before response finalization runs.
                work.InboxSettlementConfirmed = true;

                return true;
            }

            LogCloseFailure(context, work.Id, result.Error.Code);

            return false;
        }
        catch (Exception exception)
        {
            LogCloseFailure(context, work.Id, exception.GetType().Name);

            return false;
        }
    }

    internal static Error Closed() =>
        new(ErrorCodes.Hub.InferenceWorkInputClosed, "This work has settled or cannot receive input. The message was kept as a draft.");

    private static Result<InferenceWorkMessageReceiptDto> ReadReplay(Result<InferenceWorkMessageReceiptDto?> replay) =>
        replay.IsFailure ? replay.Error : replay.Value is { } receipt ? receipt : Closed();

    private static IResult MessageResult(HttpContext context, Result<InferenceWorkMessageReceiptDto> result) =>
        Results.Json(ApiResponse<InferenceWorkMessageReceiptDto>.FromResult(result, TraceId(context)),
            ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageReceiptDto,
            statusCode: result.IsSuccess ? StatusCodes.Status200OK : ResolveStatus(result.Error));

    private static int ResolveStatus(Error error) => error.Code switch
    {
        ErrorCodes.Hub.InferenceWorkNotFound => StatusCodes.Status404NotFound,
        ErrorCodes.Hub.InferenceWorkInputClosed or ErrorCodes.Hub.InferenceWorkInputConflict => StatusCodes.Status409Conflict,
        ErrorCodes.Hub.InferenceWorkInputInvalid => StatusCodes.Status400BadRequest,
        _ => Primitives.ArcanumErrorMapper.ResolveStatusCode(error.Code),
    };

    private static string TraceId(HttpContext context) => Activity.Current?.Id ?? context.TraceIdentifier;

    private static void LogCloseFailure(HttpContext context, Guid id, string reason) =>
        context.RequestServices.GetService<ILoggerFactory>()
            ?.CreateLogger(typeof(InferenceWorkMessages).FullName!)
            .LogWarning("Could not close the durable inbox for work {WorkId} ({Reason}).", id, reason);
}
