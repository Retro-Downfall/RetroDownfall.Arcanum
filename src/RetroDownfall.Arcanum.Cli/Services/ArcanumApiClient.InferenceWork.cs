using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Cli.Services;

public sealed partial class ArcanumApiClient
{
    public Task<Result<InferenceWorkStatusDto[]>> ListInferenceWorkAsync(
        CancellationToken cancellationToken = default) =>
        GetApiAsync("api/intelligence/work", ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDtoArray,
            cancellationToken);

    public Task<Result<InferenceWorkStatusDto>> GetInferenceWorkAsync(
        Guid workId, CancellationToken cancellationToken = default) =>
        GetApiAsync($"api/intelligence/work/{workId:D}", ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto,
            cancellationToken);

    public Task<Result<InferenceWorkStatusDto>> StopInferenceWorkAsync(
        Guid workId, CancellationToken cancellationToken = default) =>
        SendRequestAsync(HttpMethod.Post, $"api/intelligence/work/{workId:D}/stop", null, null,
            ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto, cancellationToken, StreamingHttpClientName);
}
