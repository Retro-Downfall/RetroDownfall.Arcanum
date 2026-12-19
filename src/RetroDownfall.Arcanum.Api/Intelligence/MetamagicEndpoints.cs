using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using RetroDownfall.Arcanum.Api.Primitives;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Data;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal static class MetamagicEndpoints
{
    internal static void MapMetamagicEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/metamagic", async (MetamagicStore store, HttpContext context, CancellationToken ct) =>
            Reply(context, await store.ExecuteAsync(null, ct).ConfigureAwait(false)))
            .WithName("GetMetamagicStatus");

        group.MapPost("/metamagic/qualification", async (MetamagicEnvelope envelope, MetamagicStore store,
            HttpContext context, CancellationToken ct) =>
            Reply(context, await store.AttestAsync(envelope, ct).ConfigureAwait(false)))
            .WithName("RecordMetamagicQualification")
            .WithLargeRequestBody();

        group.MapPost("/metamagic/selection", async (MetamagicCommand command, MetamagicStore store,
            HttpContext context, CancellationToken ct) =>
            Reply(context, await store.ExecuteAsync(command, ct).ConfigureAwait(false)))
            .WithName("SelectMetamagicRevision");
    }

    private static IResult Reply(HttpContext context, Result<MetamagicStatus> result) =>
        Results.Json(ApiResponse<MetamagicStatus>.FromResult(result, Activity.Current?.Id ?? context.TraceIdentifier),
            ArcanumJsonContext.Default.ApiResponseMetamagicStatus,
            statusCode: result.IsSuccess ? StatusCodes.Status200OK : ArcanumErrorMapper.ResolveStatusCode(result.Error.Code));
}
