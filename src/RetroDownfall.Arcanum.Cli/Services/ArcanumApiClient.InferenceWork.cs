using System.Text.Json;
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

    public Task<Result<InferenceWorkMessageReceiptDto>> SendInferenceWorkMessageAsync(
        Guid workId, InferenceWorkMessageRequest message, CancellationToken cancellationToken = default) =>
        SendRequestAsync(HttpMethod.Post, $"api/intelligence/work/{workId:D}/messages",
            JsonSerializer.SerializeToUtf8Bytes(message, ArcanumJsonContext.Default.InferenceWorkMessageRequest),
            JsonUtf8ContentType, ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageReceiptDto,
            cancellationToken, StreamingHttpClientName);

    public Task<Result<InferenceWorkMessageReceiptDto>> GetInferenceWorkMessageAsync(
        Guid workId, Guid messageId, CancellationToken cancellationToken = default) =>
        SendRequestAsync(HttpMethod.Get, $"api/intelligence/work/{workId:D}/messages/{messageId:D}", null, null,
            ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageReceiptDto, cancellationToken,
            StreamingHttpClientName);

    public Task<Result<InferenceWorkMessageDraftDto>> GetInferenceWorkMessageDraftAsync(
        Guid workId, Guid messageId, CancellationToken cancellationToken = default) =>
        SendRequestAsync(HttpMethod.Get, $"api/intelligence/work/{workId:D}/messages/{messageId:D}/draft", null, null,
            ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageDraftDto, cancellationToken,
            StreamingHttpClientName);

    public Task<Result<InferenceWorkMessageReceiptDto[]>> ListInferenceWorkMessagesAsync(
        Guid workId, CancellationToken cancellationToken = default) =>
        SendRequestAsync(HttpMethod.Get, $"api/intelligence/work/{workId:D}/messages", null, null,
            ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageReceiptDtoArray, cancellationToken,
            StreamingHttpClientName);

    public Task<Result<InferenceWorkStatusDto>> StopInferenceWorkAsync(
        Guid workId, CancellationToken cancellationToken = default) =>
        SendRequestAsync(HttpMethod.Post, $"api/intelligence/work/{workId:D}/stop", null, null,
            ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto, cancellationToken, StreamingHttpClientName);
}
