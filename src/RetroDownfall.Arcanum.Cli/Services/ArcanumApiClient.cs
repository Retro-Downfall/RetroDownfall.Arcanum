using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Api.Models;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.CommLink;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Conclave;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Intelligence.Spells;
using RetroDownfall.Arcanum.Core.Mcp;
using RetroDownfall.Arcanum.Core.Memory;
using RetroDownfall.Arcanum.Core.Operations;
using RetroDownfall.Arcanum.Core.Pattern.Entities;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.ProvingGrounds;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Wards;
using RetroDownfall.Arcanum.Core.Weave;
using RetroDownfall.Arcanum.Core.Workspaces;
using RetroDownfall.Arcanum.Infrastructure.Security;

namespace RetroDownfall.Arcanum.Cli.Services;

public sealed partial class ArcanumApiClient(
    IHttpClientFactory httpClientFactory,
    ArcanumApiCredentialLease credentialLease)
{
    public const string StreamingHttpClientName = "ArcanumApi";

    public const string RequestHttpClientName = "ArcanumApiRequest";

    /// <summary>
    /// How long a call on the short-call client may wait for the host to start answering. It bounds
    /// only the time to the response headers: never a response body, a stream, or any call routed to
    /// the unbounded streaming client (DESIGN 2.1).
    /// </summary>
    internal static readonly TimeSpan DefaultRequestResponseHeadersTimeout = TimeSpan.FromMinutes(5);

    internal TimeSpan RequestResponseHeadersTimeout { get; init; } = DefaultRequestResponseHeadersTimeout;

    /// <summary>
    /// The clock the response-headers deadline runs on. Production uses the system clock; a test
    /// substitutes one it advances by hand so a deadline never depends on how fast a thread runs.
    /// </summary>
    internal TimeProvider HeadersDeadlineClock { get; init; } = TimeProvider.System;

    /// <summary>
    /// The most characters one line of an NDJSON or Chronicle stream may hold before it is discarded
    /// with a diagnostic. Without it a stream that never ends a line grows the client without bound.
    /// </summary>
    internal int MaxStreamLineLength { get; init; } = BoundedLineReader.DefaultMaxLineLength;

    /// <summary>
    /// The one rule for who carries the headers deadline: a call on the short-call client does, a
    /// call on any other client (the unbounded streaming client) never does. Every call that has no
    /// Arcanum-owned expected duration is therefore exempt by being issued on the streaming client,
    /// and the choice of client at each call site is the whole policy. The CLI's two API clients
    /// both read it from here so they cannot drift.
    /// </summary>
    internal static TimeSpan? ResponseHeadersDeadlineFor(
        string httpClientName,
        TimeSpan requestResponseHeadersTimeout) =>
        string.Equals(httpClientName, RequestHttpClientName, StringComparison.Ordinal)
            ? requestResponseHeadersTimeout
            : null;

    /// <summary>Operator-facing copy when an SSE/NDJSON stream disconnects mid-flight.</summary>
    public const string StreamDisconnectMessage =
        "The connection to the Arcanum API was lost before the stream completed.";

    /// <summary>Operator-facing copy when a stream/request times out (HttpClient cancel, not Ctrl+C).</summary>
    public const string StreamTimeoutMessage =
        "The request to the Arcanum API timed out. The server may be busy with a long-running model operation.";

    /// <summary>Operator-facing copy when the API cannot be reached at all.</summary>
    public const string StreamUnreachableMessage =
        "API is unreachable. Is 'arcanum serve' running in a background terminal?";

    /// <summary>Operator-facing copy when the stream completes with no result payload.</summary>
    public const string StreamEmptyResultMessage =
        "Stream ended without a result.";

    /// <summary>Hint appended to stream-failure messages so operators know how to diagnose.</summary>
    public const string StreamDoctorHint =
        "Run 'arcanum doctor' to diagnose, or confirm 'arcanum serve' is running.";

    private static string? TryMapStreamReadFailure(Exception exception, CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            throw exception;
        }

        return exception switch
        {
            OperationCanceledException => StreamTimeoutMessage,
            IOException => StreamDisconnectMessage,
            HttpRequestException => StreamUnreachableMessage,
            _ => null,
        };
    }

    /// <summary>
    /// Reads the body of a non-success stream response. The body travels over the same connection as
    /// the stream would have, so a host that drops while answering must surface as the shared transport
    /// copy a stream read failure gets, never as an exception that escapes the async iterator. The
    /// caller yields <c>Failure</c> as its terminal error frame; a null <c>Bytes</c> with no failure
    /// means the body was over the buffering cap.
    /// </summary>
    private static async Task<(byte[]? Bytes, string? Failure)> TryReadStreamErrorBodyAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        try
        {
            byte[]? bytes = await TryReadCappedContentAsync(content, MaxResponseBytes, cancellationToken)
                .ConfigureAwait(false);

            return (bytes, null);
        }
        catch (Exception exception)
        {
            string? failure = TryMapStreamReadFailure(exception, cancellationToken);

            if (failure is null)
            {
                throw;
            }

            return (null, failure);
        }
    }

    private static T? TryDeserialize<T>(byte[] bytes, JsonTypeInfo<T> typeInfo) where T : class
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(bytes, typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly Error RequestTimeoutError = new(
        ErrorCodes.Connection.Timeout,
        "The request to the Arcanum API timed out. The server may be busy with a long-running model operation.");

    private static readonly Error RequestUnreachableError = new(
        ErrorCodes.Connection.Unreachable,
        "API is unreachable. Is 'arcanum serve' running in a background terminal?");

    private static readonly Error RequestDisconnectedError = new(
        ErrorCodes.Connection.Unreachable,
        "The connection to the Arcanum API was lost before the response completed.");

    private static readonly Error RequestUnexpectedError = new(
        "Api.UnexpectedError",
        "An unexpected error occurred while calling the Arcanum API.");

    private static readonly Error InvalidResponseError = new(
        "Api.InvalidResponse",
        "Empty or invalid response from API.");

    private static readonly Error ApiRequestFailedError = new(
        "Api.Error",
        "Request failed.");

    /// <summary>
    /// Hard cap on a single buffered API response body. Generous for any legitimate JSON envelope
    /// this API returns, but bounds CLI memory use if the local API ever misbehaves or a
    /// misconfigured/compromised process is answering on the configured base address.
    /// </summary>
    private const long MaxResponseBytes = 64 * 1024 * 1024;

    private static readonly Error ResponseTooLargeError = new(
        "Api.ResponseTooLarge",
        "The API response exceeded the maximum allowed size and was not read.");

    /// <summary>
    /// Reads <paramref name="content"/> up to <paramref name="maxBytes"/>, returning <c>null</c>
    /// (without buffering the rest) when the response is — or grows to be — larger than that, rather
    /// than <see cref="HttpContent.ReadAsByteArrayAsync(CancellationToken)"/>'s unbounded buffering.
    /// </summary>
    private static async Task<byte[]?> TryReadCappedContentAsync(
        HttpContent content,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        long? declaredLength = content.Headers.ContentLength;

        if (declaredLength is { } length && length > maxBytes)
        {
            return null;
        }

        Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        await using (stream.ConfigureAwait(false))
        {
            using MemoryStream buffer = new();

            byte[] chunk = new byte[81_920];

            long total = 0;

            int read;

            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;

                if (total > maxBytes)
                {
                    return null;
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            return buffer.ToArray();
        }
    }

    private static readonly MediaTypeHeaderValue JsonUtf8ContentType = new("application/json") { CharSet = "utf-8" };

    private async Task<Result<T>> SendRequestAsync<T>(
        HttpMethod method,
        string relativePath,
        byte[]? body,
        MediaTypeHeaderValue? contentType,
        JsonTypeInfo<ApiResponse<T>> responseTypeInfo,
        Func<HttpResponseMessage, byte[], ApiResponse<T>?, Result<T>> mapResponse,
        CancellationToken cancellationToken,
        string httpClientName = RequestHttpClientName,
        string? idempotencyKey = null,
        bool retryResponseBodyIOExceptionOnce = false,
        Action? onResponseBodyRetry = null)
    {
        HttpClient client = httpClientFactory.CreateClient(httpClientName);

        try
        {
            bool retriedResponseBody = false;

            while (true)
            {
                HttpRequestMessage CreateRequest()
                {
                    HttpRequestMessage request = new(method, relativePath);

                    if (body is not null)
                    {
                        ByteArrayContent content = new(body);

                        if (contentType is not null)
                        {
                            content.Headers.ContentType = contentType;
                        }

                        request.Content = content;
                    }

                    if (idempotencyKey is not null)
                    {
                        _ = request.Headers.TryAddWithoutValidation(
                            ArcanumApiHeaders.IdempotencyKey,
                            idempotencyKey);
                    }

                    return request;
                }

                // Only the short-call client carries the headers deadline; the streaming client is the
                // home of every call that has no expected duration and stays unbounded.
                using ArcanumAuthenticatedHttpResponse sent =
                    await ArcanumAuthenticatedHttpSender.SendAsync(
                        client,
                        credentialLease,
                        CreateRequest,
                        HttpCompletionOption.ResponseHeadersRead,
                        canReplayAfterUnauthorized: true,
                        ArcanumAuthenticatedHttpSender.PresenceProbeTimeout,
                        cancellationToken,
                        ResponseHeadersDeadlineFor(httpClientName, RequestResponseHeadersTimeout),
                        HeadersDeadlineClock)
                    .ConfigureAwait(false);

                if (!sent.IsAuthenticated)
                {
                    return Result<T>.Failure(
                        ArcanumApiCredentialFailureMapper.ToError(sent.Credentials));
                }

                HttpResponseMessage response = sent.Response!;

                byte[]? responseBytes;

                try
                {
                    responseBytes = await TryReadCappedContentAsync(
                            response.Content,
                            MaxResponseBytes,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (IOException) when (
                    retryResponseBodyIOExceptionOnce
                    && !retriedResponseBody)
                {
                    retriedResponseBody = true;

                    // The answer that is about to come back describes the resend, not the first send.
                    onResponseBodyRetry?.Invoke();

                    continue;
                }

                if (responseBytes is null)
                {
                    return Result<T>.Failure(ResponseTooLargeError);
                }

                ApiResponse<T>? envelope = TryDeserialize(responseBytes, responseTypeInfo);

                return mapResponse(response, responseBytes, envelope);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Result<T>.Failure(RequestTimeoutError);
        }
        catch (HttpRequestException)
        {
            return Result<T>.Failure(RequestUnreachableError);
        }
        catch (IOException)
        {
            // Distinct from HttpRequestException: this is the connection dropping mid-response (e.g.
            // the local 'arcanum serve' process crashing while streaming the body), thrown by the
            // content stream read inside TryReadCappedContentAsync rather than by SendAsync itself.
            return Result<T>.Failure(RequestDisconnectedError);
        }
        catch (Exception)
        {
            // Last-resort catch-all so an unanticipated failure (e.g. a handler-level exception)
            // surfaces as a normal Result.Failure + exit code 1, rather than propagating past every
            // command method to System.CommandLine's generic top-level exception handler.
            // Any genuine user-requested cancellation was already rethrown by the OperationCanceledException
            // catch above, so nothing reaching here should be treated as a cancellation.
            return Result<T>.Failure(RequestUnexpectedError);
        }
    }

    private async Task<Result<T>> SendRequestAsync<T>(
        HttpMethod method,
        string relativePath,
        byte[]? body,
        MediaTypeHeaderValue? contentType,
        JsonTypeInfo<ApiResponse<T>> responseTypeInfo,
        Func<ApiResponse<T>, Result<T>> mapSuccess,
        CancellationToken cancellationToken,
        string httpClientName = RequestHttpClientName,
        string? idempotencyKey = null,
        bool retryResponseBodyIOExceptionOnce = false,
        Action? onResponseBodyRetry = null)
    {
        return await SendRequestAsync(
            method,
            relativePath,
            body,
            contentType,
            responseTypeInfo,
            (response, _, envelope) =>
            {
                if (response.IsSuccessStatusCode)
                {
                    if (envelope is null)
                    {
                        return Result<T>.Failure(InvalidResponseError);
                    }

                    if (!envelope.IsSuccess)
                    {
                        Error err = envelope.Error ?? ApiRequestFailedError;

                        return Result<T>.Failure(err);
                    }

                    return mapSuccess(envelope);
                }

                if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<T>.Failure(envelope.Error.Value);
                }

                string fallback = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                return Result<T>.Failure(new Error("Api.HttpError", fallback));
            },
            cancellationToken,
            httpClientName,
            idempotencyKey,
            retryResponseBodyIOExceptionOnce,
            onResponseBodyRetry).ConfigureAwait(false);
    }

    private async Task<Result<T>> SendRequestAsync<T>(
        HttpMethod method,
        string relativePath,
        byte[]? body,
        MediaTypeHeaderValue? contentType,
        JsonTypeInfo<ApiResponse<T>> responseTypeInfo,
        CancellationToken cancellationToken,
        string httpClientName = RequestHttpClientName)
    {
        return await SendRequestAsync(
            method,
            relativePath,
            body,
            contentType,
            responseTypeInfo,
            static envelope => Result<T>.Success(envelope.Data!),
            cancellationToken,
            httpClientName).ConfigureAwait(false);
    }

    public Task<Result<MetamagicStatus>> GetMetamagicStatusAsync(MetamagicCommand? command, CancellationToken cancellationToken) =>
        SendRequestAsync(
            command is null ? HttpMethod.Get : HttpMethod.Post,
            command is null ? "api/metamagic" : "api/metamagic/selection",
            command is null ? null : JsonSerializer.SerializeToUtf8Bytes(command, ArcanumJsonContext.Default.MetamagicCommand),
            command is null ? null : JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseMetamagicStatus,
            cancellationToken);

    private static string BuildQueryString(string path, params (string Key, string? Value)[] parameters)
    {
        List<string> parts = new(parameters.Length);

        foreach ((string key, string? value) in parameters)
        {
            if (!string.IsNullOrEmpty(value))
            {
                parts.Add($"{key}={Uri.EscapeDataString(value)}");
            }
        }

        return parts.Count == 0 ? path : $"{path}?{string.Join('&', parts)}";
    }

    #region Durable operations

    public Task<Result<ListPageResult<LongRunningOperationDto>>> GetOperationsAsync(
        string? kind = null,
        string? state = null,
        int limit = LongRunningOperationQuery.DefaultLimit,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            "api/operations",
            ("kind", kind),
            ("state", state),
            ("limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        return SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseListPageResultLongRunningOperationDto,
            cancellationToken);
    }

    public Task<Result<LongRunningOperationDto>> GetOperationAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            HttpMethod.Get,
            $"api/operations/{id:D}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseLongRunningOperationDto,
            cancellationToken);

    public Task<Result<LongRunningOperationDto>> CancelOperationAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            HttpMethod.Post,
            $"api/operations/{id:D}/cancel",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseLongRunningOperationDto,
            cancellationToken);

    /// <summary>
    /// Resets the operation for another attempt and answers when the host has finished. Retrying a Long Rest sweep also runs the
    /// reconciler's ordinary recovery pass inline, over every operation then eligible for recovery whatever its kind, so how long the
    /// call takes grows with the recovery backlog and has no Arcanum-owned expected duration: it uses the unbounded streaming client
    /// rather than the headers deadline, which would report a retry the host durably recorded as <c>Connection.Timeout</c> and cancel
    /// the pass with it.
    /// </summary>
    public Task<Result<LongRunningOperationDto>> RetryOperationAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            HttpMethod.Post,
            $"api/operations/{id:D}/retry",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseLongRunningOperationDto,
            cancellationToken,
            StreamingHttpClientName);

    /// <summary>
    /// Runs the reconciliation sweep inline on the host, over up to 500 durable operations, and answers
    /// when it has finished. Durable operations have no Arcanum-owned expected duration, so the call
    /// uses the unbounded streaming client rather than the headers deadline.
    /// </summary>
    public Task<Result<LongRunningOperationReconciliationSummary>> ReconcileOperationsAsync(
        CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            HttpMethod.Post,
            "api/operations/reconcile",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseLongRunningOperationReconciliationSummary,
            cancellationToken,
            StreamingHttpClientName);

    #endregion

    #region Conclave / A2A

    public Task<Result<ConclaveStatusDto>> GetConclaveStatusAsync(CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            HttpMethod.Get,
            "api/conclave/status",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseConclaveStatusDto,
            cancellationToken);

    /// <summary>
    /// Dispatches a Sending to a remote A2A agent and waits for its terminal result. Cancelling
    /// <paramref name="cancellationToken"/> also cancels the remote task. The wait has no expected
    /// duration, so the call uses the unbounded streaming client rather than the headers deadline.
    /// </summary>
    public Task<Result<SendingDispatchDto>> DispatchSendingAsync(
        string agentUrl,
        string goal,
        string? name,
        bool continuable = false,
        string? skillId = null,
        string[]? acceptedOutputModes = null,
        bool callback = false,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            new DispatchSendingRequest(
                agentUrl,
                goal,
                name,
                continuable ? true : null,
                skillId,
                acceptedOutputModes,
                callback ? true : null),
            ArcanumJsonContext.Default.DispatchSendingRequest);

        return SendRequestAsync(
            HttpMethod.Post,
            "api/conclave/sendings",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSendingDispatchDto,
            cancellationToken,
            StreamingHttpClientName);
    }

    public Task<Result<SendingDispatchDto>> ContinueSendingAsync(
        string agentUrl,
        string taskId,
        string message,
        bool continuable = false,
        string? skillId = null,
        string[]? acceptedOutputModes = null,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            new ContinueSendingRequest(agentUrl, message, continuable ? true : null, skillId, acceptedOutputModes),
            ArcanumJsonContext.Default.ContinueSendingRequest);

        return SendRequestAsync(
            HttpMethod.Post,
            $"api/conclave/sendings/{Uri.EscapeDataString(taskId)}/continue",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSendingDispatchDto,
            cancellationToken,
            StreamingHttpClientName);
    }

    #endregion

    /// <summary>
    /// One non-streaming model turn. It answers only when the turn, tool rounds included, is done,
    /// and a turn has no Arcanum-owned duration, so the call uses the unbounded streaming client
    /// rather than the headers deadline.
    /// </summary>
    public async Task<Result<string>> AskAsync(PingRequest body, CancellationToken cancellationToken)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, ArcanumJsonContext.Default.PingRequest);

        Result<PromptResponseDto> result = await SendRequestAsync(
            HttpMethod.Post,
            "api/intelligence/ping",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponsePromptResponseDto,
            cancellationToken,
            StreamingHttpClientName).ConfigureAwait(false);

        return result.IsSuccess
            ? Result<string>.Success(result.Value?.Text ?? string.Empty)
            : Result<string>.Failure(result.Error);
    }

    public async Task<Result<ContextPreviewResult>> PreviewContextAsync(
        ContextPreviewRequest request,

        CancellationToken cancellationToken = default)

    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request,

            ArcanumJsonContext.Default.ContextPreviewRequest);

        return await SendRequestAsync(
            HttpMethod.Post,

            "api/intelligence/context/inspect",

            json,

            JsonUtf8ContentType,

            ArcanumJsonContext.Default.ApiResponseContextPreviewResult,

            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SemanticSearchResult>> DivineSessionsAsync(
        SemanticSearchRequest request,
        CancellationToken cancellationToken)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.SemanticSearchRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/sessions/divine",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSemanticSearchResult,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<bool>> SubmitHumanResponseAsync(
        string promptId,
        string answer,
        CancellationToken cancellationToken)
    {
        SubmitHumanResponseRequest body = new(promptId, answer);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, ArcanumJsonContext.Default.SubmitHumanResponseRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/intelligence/human-response",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            static (response, _, envelope) =>
            {
                if (response.IsSuccessStatusCode)
                {
                    if (envelope is null)
                    {
                        return Result<bool>.Failure(InvalidResponseError);
                    }

                    if (!envelope.IsSuccess)
                    {
                        Error err = envelope.Error ?? ApiRequestFailedError;

                        return Result<bool>.Failure(err);
                    }

                    if (envelope.Data != true)
                    {
                        return Result<bool>.Failure(
                            new Error("Api.InvalidResponse", "Expected human-response success envelope with data true."));
                    }

                    return Result<bool>.Success(true);
                }

                if ((int)response.StatusCode == 404)
                {
                    if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                    {
                        return Result<bool>.Failure(envelope.Error.Value);
                    }

                    return Result<bool>.Failure(
                        new Error(ErrorCodes.Intelligence.HumanPromptNotFound, "No active ask_human prompt matches that promptId."));
                }

                if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<bool>.Failure(envelope.Error.Value);
                }

                string fallback = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                return Result<bool>.Failure(new Error("Api.HttpError", fallback));
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<IReadOnlyList<McpServerInfo>>> GetMcpServersAsync(CancellationToken cancellationToken = default)
    {
        Result<McpServerInfo[]> result = await SendRequestAsync(
            HttpMethod.Get,
            "api/mcp",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseMcpServerInfoArray,
            static envelope => envelope.Data is null
                ? Result<McpServerInfo[]>.Failure(new Error("Api.InvalidResponse", "MCP servers payload was empty."))
                : Result<McpServerInfo[]>.Success(envelope.Data),
            cancellationToken).ConfigureAwait(false);

        if (!result.IsSuccess)
        {
            return Result<IReadOnlyList<McpServerInfo>>.Failure(result.Error!);
        }

        return Result<IReadOnlyList<McpServerInfo>>.Success(result.Value!);
    }

    public async Task<Result<McpServerInfo>> GetMcpServerAsync(
        string serverName,
        string? workingDirectory,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            $"api/mcp/{Uri.EscapeDataString(serverName)}",
            ("workingDirectory", workingDirectory));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseMcpServerInfo,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<Result<bool>> StartMcpServerAsync(
        string serverName,
        string? workingDirectory,
        CancellationToken cancellationToken = default) =>
        ChangeMcpServerStateAsync(
            serverName,
            "start",
            workingDirectory,
            cancellationToken);

    public Task<Result<bool>> StopMcpServerAsync(
        string serverName,
        string? workingDirectory,
        CancellationToken cancellationToken = default) =>
        ChangeMcpServerStateAsync(
            serverName,
            "stop",
            workingDirectory,
            cancellationToken);

    public Task<Result<bool>> RestartMcpServerAsync(
        string serverName,
        string? workingDirectory,
        CancellationToken cancellationToken = default) =>
        ChangeMcpServerStateAsync(
            serverName,
            "restart",
            workingDirectory,
            cancellationToken);

    private async Task<Result<bool>> ChangeMcpServerStateAsync(
        string serverName,
        string action,
        string? workingDirectory,
        CancellationToken cancellationToken)
    {
        string path = BuildQueryString(
            $"api/mcp/{Uri.EscapeDataString(serverName)}/{action}",
            ("workingDirectory", workingDirectory));

        return await SendRequestAsync(
            HttpMethod.Post,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<WorkspaceInfo[]>> GetWorkspacesAsync(CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            "api/workspaces",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseWorkspaceInfoArray,
            static envelope => Result<WorkspaceInfo[]>.Success(envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<WorkspaceInfo>> GetWorkspaceAsync(
        string workspaceId,
        CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            $"api/workspaces/{Uri.EscapeDataString(workspaceId)}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseWorkspaceInfo,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<WorkspaceInfo>> RegisterWorkspaceAsync(
        CreateWorkspaceRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request,
            ArcanumJsonContext.Default.CreateWorkspaceRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/workspaces",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseWorkspaceInfo,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> UnregisterWorkspaceAsync(
        string workspaceId,
        CancellationToken cancellationToken = default) =>
        await DeleteReturningNoContentAsync(
            $"api/workspaces/{Uri.EscapeDataString(workspaceId)}",
            cancellationToken).ConfigureAwait(false);

    public async Task<Result<FileListResult>> ListWorkspaceFilesAsync(
        string workspaceId,
        string? relativePath,
        bool recursive,
        CancellationToken cancellationToken = default) =>
        await ListWorkspaceFilesAsync(
            workspaceId,
            relativePath,
            recursive,
            cursor: null,
            cancellationToken).ConfigureAwait(false);

    public async Task<Result<FileListResult>> ListWorkspaceFilesAsync(
        string workspaceId,
        string? relativePath,
        bool recursive,
        string? cursor,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            $"api/workspaces/{Uri.EscapeDataString(workspaceId)}/files",
            ("relativePath", relativePath),
            ("recursive", recursive ? "true" : "false"),
            ("cursor", cursor));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseFileListResult,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<FileEntry>> GetWorkspaceFileInfoAsync(
        string workspaceId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            $"api/workspaces/{Uri.EscapeDataString(workspaceId)}/files/info",
            ("relativePath", relativePath));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseFileEntry,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<FileReadResult>> ReadWorkspaceFileAsync(
        string workspaceId,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            $"api/workspaces/{Uri.EscapeDataString(workspaceId)}/files/contents",
            ("relativePath", relativePath));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseFileReadResult,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<WorkspaceSearchResult[]>> SearchWorkspaceAsync(
        string workspaceId,
        WorkspaceSemanticSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request,
            ArcanumJsonContext.Default.WorkspaceSemanticSearchRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/workspaces/{Uri.EscapeDataString(workspaceId)}/files/divine",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseWorkspaceSearchResultArray,
            static envelope => Result<WorkspaceSearchResult[]>.Success(
                envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<bool>> IndexWorkspaceAsync(
        string workspaceId,
        CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/workspaces/{Uri.EscapeDataString(workspaceId)}/files/index",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<WorkspaceIndexStatusDto>> GetWorkspaceIndexStatusAsync(
        string workspaceId,
        CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            $"api/workspaces/{Uri.EscapeDataString(workspaceId)}/files/index/status",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseWorkspaceIndexStatusDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<WorkspaceFileChunkPage>> GetWorkspaceChunksAsync(
        string workspaceId,
        string? relativePath,
        int? limit,
        int? offset,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            $"api/workspaces/{Uri.EscapeDataString(workspaceId)}/files/chunks",
            ("relativePath", relativePath),
            ("limit", limit?.ToString(CultureInfo.InvariantCulture)),
            ("offset", offset?.ToString(CultureInfo.InvariantCulture)));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseWorkspaceFileChunkPage,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<string>> ReloadMcpAsync(OptionalWorkspaceRequest request, CancellationToken cancellationToken)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.OptionalWorkspaceRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/mcp/reload",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseString,
            static envelope => Result<string>.Success(envelope.Data ?? string.Empty),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the host what trusting the workspace's <c>mcp.json</c> would allow, from the host's own copy of
    /// the file, so the operator reads the bytes the host would bind trust to.
    /// </summary>
    public async Task<Result<McpWorkspaceTrustPreview>> PreviewMcpWorkspaceTrustAsync(
        OptionalWorkspaceRequest request,
        CancellationToken cancellationToken)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request,
            ArcanumJsonContext.Default.OptionalWorkspaceRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/mcp/trust-workspace/preview",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseMcpWorkspaceTrustPreview,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<bool>> TrustMcpWorkspaceAsync(
        McpTrustWorkspaceRequest request,
        CancellationToken cancellationToken)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request,
            ArcanumJsonContext.Default.McpTrustWorkspaceRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/mcp/trust-workspace",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Invokes one tool on an external MCP server and answers when the tool returns. A tool has no
    /// Arcanum-owned duration, so the call uses the unbounded streaming client rather than the
    /// headers deadline.
    /// </summary>
    public async Task<Result<McpToolInvokeResponse>> InvokeDiagnosticMcpToolAsync(
        McpToolInvokeRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request,
            ArcanumJsonContext.Default.McpToolInvokeRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/mcp/tools/invoke",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseMcpToolInvokeResponse,
            cancellationToken,
            StreamingHttpClientName).ConfigureAwait(false);
    }

    public async Task<Result<WorkspaceArsenalDto>> GetWorkspaceArsenalAsync(OptionalWorkspaceRequest request, CancellationToken cancellationToken)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.OptionalWorkspaceRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/intelligence/arsenal",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseWorkspaceArsenalDto,
            static envelope => envelope.Data is null
                ? Result<WorkspaceArsenalDto>.Failure(new Error("Api.InvalidResponse", "Arsenal payload was empty."))
                : Result<WorkspaceArsenalDto>.Success(envelope.Data),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<PatternSnapshot>> PerceivePatternAsync(string directory, CancellationToken cancellationToken = default)
    {
        string encoded = Uri.EscapeDataString(directory);

        return await SendRequestAsync(
            HttpMethod.Get,
            $"api/perception/look?directory={encoded}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponsePatternSnapshot,
            static envelope => envelope.Data is null
                ? Result<PatternSnapshot>.Failure(new Error("Api.InvalidResponse", "Perception payload was empty."))
                : Result<PatternSnapshot>.Success(envelope.Data),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SessionQueryResult>> QuerySessionsAsync(
        int? limit = null,
        DateTimeOffset? beforeUpdatedAt = null,
        CancellationToken cancellationToken = default)
    {
        return await QuerySessionsAsync(
            new SessionQueryRequest(
                Limit: limit,
                BeforeUpdatedAt: beforeUpdatedAt),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SessionQueryResult>> QuerySessionsAsync(
        SessionQueryRequest request,
        CancellationToken cancellationToken = default)
    {
        string query = BuildQueryString(
            "api/sessions",
            ("campaignId", request.CampaignId?.ToString("D")),
            ("status", request.Status),
            ("search", request.Search),
            ("title", request.Title),
            ("role", request.Role?.ToString().ToLowerInvariant()),
            ("model", request.Model),
            ("from", request.From?.ToString("O", CultureInfo.InvariantCulture)),
            ("to", request.To?.ToString("O", CultureInfo.InvariantCulture)),
            ("limit", request.Limit?.ToString(CultureInfo.InvariantCulture)),
            ("beforeUpdatedAt", request.BeforeUpdatedAt?.ToString("O", CultureInfo.InvariantCulture)));

        return await SendRequestAsync(
            HttpMethod.Get,
            query,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSessionQueryResult,
            static envelope => Result<SessionQueryResult>.Success(
                envelope.Data ?? new SessionQueryResult([], null, false)),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SessionAnalytics>> GetSessionAnalyticsAsync(CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            "api/sessions/analytics",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSessionAnalytics,
            static envelope => envelope.Data is null
                ? Result<SessionAnalytics>.Failure(new Error("Api.InvalidResponse", "Session analytics payload was empty."))
                : Result<SessionAnalytics>.Success(envelope.Data),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> RestAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        Result<bool> result = await SendRequestAsync(
            HttpMethod.Post,
            $"api/sessions/{sessionId:D}/rest",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            static (response, responseBytes, boolEnvelope) =>
            {
                if (response.StatusCode == System.Net.HttpStatusCode.Accepted)
                {
                    if (boolEnvelope is { IsSuccess: true, Data: true })
                    {
                        return Result<bool>.Success(true);
                    }

                    if (boolEnvelope is not null && boolEnvelope is { IsSuccess: false, Error: not null })
                    {
                        return Result<bool>.Failure(boolEnvelope.Error.Value);
                    }

                    return Result<bool>.Failure(
                        new Error("Api.InvalidResponse", "Expected ApiResponse JSON body on 202 Accepted."));
                }

                if ((int)response.StatusCode == 404)
                {
                    if (boolEnvelope is not null && boolEnvelope is { IsSuccess: false, Error: not null })
                    {
                        return Result<bool>.Failure(boolEnvelope.Error.Value);
                    }

                    return Result<bool>.Failure(
                        new Error(ErrorCodes.Session.NotFound, "No session exists with that id."));
                }

                if ((int)response.StatusCode == 503)
                {
                    if (boolEnvelope is not null && boolEnvelope is { IsSuccess: false, Error: not null })
                    {
                        return Result<bool>.Failure(boolEnvelope.Error.Value);
                    }

                    return Result<bool>.Failure(
                        new Error(
                            ErrorCodes.Session.RestQueueFull,
                            "Campaign Log consolidation could not be queued; the queue is full. Try again shortly."));
                }

                ApiResponse<string>? envelope = TryDeserialize(responseBytes, ArcanumJsonContext.Default.ApiResponseString);

                if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<bool>.Failure(envelope.Error.Value);
                }

                string fallback = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                return Result<bool>.Failure(new Error("Api.HttpError", fallback));
            },
            cancellationToken).ConfigureAwait(false);

        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
    }

    public Task<Result<SessionDetailDto>> GetSessionAsync(Guid id, CancellationToken cancellationToken = default) =>
        GetSessionAsync(id, null, cancellationToken);

    public async Task<Result<SessionDetailDto>> GetSessionAsync(Guid id, Guid? interruptedToolEffectAfter, CancellationToken cancellationToken)
    {
        string path = $"api/sessions/{id:D}";

        if (interruptedToolEffectAfter is { } cursor) path += $"?interruptedToolEffectAfter={cursor:D}";

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSessionDetailDto,
            static (response, _, envelope) =>
            {
                if (response.IsSuccessStatusCode)
                {
                    if (envelope is null)
                    {
                        return Result<SessionDetailDto>.Failure(InvalidResponseError);
                    }

                    if (!envelope.IsSuccess)
                    {
                        Error err = envelope.Error ?? ApiRequestFailedError;

                        return Result<SessionDetailDto>.Failure(err);
                    }

                    if (envelope.Data is null)
                    {
                        return Result<SessionDetailDto>.Failure(
                            new Error("Api.InvalidResponse", "Session payload was empty."));
                    }

                    return Result<SessionDetailDto>.Success(envelope.Data);
                }

                if ((int)response.StatusCode == 404)
                {
                    if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                    {
                        return Result<SessionDetailDto>.Failure(envelope.Error.Value);
                    }

                    return Result<SessionDetailDto>.Failure(
                        new Error(ErrorCodes.Session.NotFound, "No session exists with that id."));
                }

                if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<SessionDetailDto>.Failure(envelope.Error.Value);
                }

                string fallback = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                return Result<SessionDetailDto>.Failure(new Error("Api.HttpError", fallback));
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SessionForkPreviewDto>> PreviewSessionForkAsync(
        Guid sourceId,
        ForkSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request, ArcanumJsonContext.Default.ForkSessionRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/sessions/{sourceId:D}/fork/preview",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSessionForkPreviewDto,
            static (response, _, envelope) =>
            {
                if (response.IsSuccessStatusCode && envelope is { IsSuccess: true, Data: not null })
                {
                    return Result<SessionForkPreviewDto>.Success(envelope.Data);
                }

                if (envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<SessionForkPreviewDto>.Failure(envelope.Error.Value);
                }

                return Result<SessionForkPreviewDto>.Failure(
                    new Error("Api.HttpError", $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}"));
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SessionDetailDto>> ForkSessionAsync(
        Guid sourceId,
        ForkSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request, ArcanumJsonContext.Default.ForkSessionRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/sessions/{sourceId:D}/fork",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSessionDetailDto,
            static (response, _, envelope) =>
            {
                if (response.IsSuccessStatusCode && envelope is { IsSuccess: true, Data: not null })
                {
                    return Result<SessionDetailDto>.Success(envelope.Data);
                }

                if (envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<SessionDetailDto>.Failure(envelope.Error.Value);
                }

                return Result<SessionDetailDto>.Failure(
                    new Error("Api.HttpError", $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}"));
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task<Result<SessionDetailDto>> UpdateSessionAsync(
        Guid id,
        UpdateSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request,
            ArcanumJsonContext.Default.UpdateSessionRequest);

        return SendRequestAsync(
            HttpMethod.Patch,
            $"api/sessions/{id:D}",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSessionDetailDto,
            cancellationToken);
    }

    public async Task<Result<EntryDto[]>> GetSessionEntriesAsync(
        Guid sessionId,
        int? offset = null,
        int? limit = null,
        CancellationToken cancellationToken = default,
        DateTimeOffset? beforeCreatedAt = null,
        Guid? beforeId = null)
    {
        string query = $"api/sessions/{sessionId:D}/entries";

        List<string> queryParts = new();

        if (offset is int off)
        {
            queryParts.Add($"offset={off}");
        }

        if (limit is int lim)
        {
            queryParts.Add($"limit={lim}");
        }

        if (beforeCreatedAt is { } before)
        {
            queryParts.Add("beforeCreatedAt=" + Uri.EscapeDataString(before.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        }

        if (beforeId is { } entryId)
        {
            queryParts.Add($"beforeId={entryId:D}");
        }

        if (queryParts.Count > 0)
        {
            query += "?" + string.Join('&', queryParts);
        }

        return await SendRequestAsync(
            HttpMethod.Get,
            query,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseEntryDtoArray,
            static (response, _, envelope) =>
            {
                if (response.IsSuccessStatusCode)
                {
                    if (envelope is null)
                    {
                        return Result<EntryDto[]>.Failure(InvalidResponseError);
                    }

                    if (!envelope.IsSuccess)
                    {
                        Error err = envelope.Error ?? ApiRequestFailedError;

                        return Result<EntryDto[]>.Failure(err);
                    }

                    if (envelope.Data is null)
                    {
                        return Result<EntryDto[]>.Failure(
                            new Error("Api.InvalidResponse", "Session entries payload was empty."));
                    }

                    return Result<EntryDto[]>.Success(envelope.Data);
                }

                if ((int)response.StatusCode == 404)
                {
                    if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                    {
                        return Result<EntryDto[]>.Failure(envelope.Error.Value);
                    }

                    return Result<EntryDto[]>.Failure(
                        new Error(ErrorCodes.Session.NotFound, "No session exists with that id."));
                }

                if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<EntryDto[]>.Failure(envelope.Error.Value);
                }

                string fallback = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                return Result<EntryDto[]>.Failure(new Error("Api.HttpError", fallback));
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SessionAttachmentDto[]>> GetSessionAttachmentsAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            $"api/sessions/{sessionId:D}/attachments",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSessionAttachmentDtoArray,
            static (response, _, envelope) =>
            {
                if (response.IsSuccessStatusCode)
                {
                    if (envelope is null)
                    {
                        return Result<SessionAttachmentDto[]>.Failure(InvalidResponseError);
                    }

                    if (!envelope.IsSuccess)
                    {
                        Error err = envelope.Error ?? ApiRequestFailedError;

                        return Result<SessionAttachmentDto[]>.Failure(err);
                    }

                    if (envelope.Data is null)
                    {
                        return Result<SessionAttachmentDto[]>.Failure(
                            new Error("Api.InvalidResponse", "Session attachments payload was empty."));
                    }

                    return Result<SessionAttachmentDto[]>.Success(envelope.Data);
                }

                if ((int)response.StatusCode == 404)
                {
                    if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                    {
                        return Result<SessionAttachmentDto[]>.Failure(envelope.Error.Value);
                    }

                    return Result<SessionAttachmentDto[]>.Failure(
                        new Error(ErrorCodes.Session.NotFound, "No session exists with that id."));
                }

                if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<SessionAttachmentDto[]>.Failure(envelope.Error.Value);
                }

                string fallback = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                return Result<SessionAttachmentDto[]>.Failure(new Error("Api.HttpError", fallback));
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Uploads one attachment. The response headers arrive only after the whole body has been sent and
    /// stored, which takes as long as the file is large, so the upload uses the unbounded streaming
    /// client rather than the headers deadline.
    /// </summary>
    public async Task<Result<SessionAttachmentDto>> UploadSessionAttachmentAsync(
        Guid sessionId,

        Stream contentStream,

        string fileName,

        string mimeType,

        CancellationToken cancellationToken = default)

    {
        try

        {
            HttpClient client = httpClientFactory.CreateClient(StreamingHttpClientName);

            long? initialPosition = contentStream.CanSeek
                ? contentStream.Position
                : null;

            int requestCount = 0;

            HttpRequestMessage CreateRequest()
            {
                if (requestCount++ > 0)
                {
                    contentStream.Position = initialPosition!.Value;
                }

                MultipartFormDataContent form = new();

                StreamContent file = new(contentStream);

                _ = file.Headers.TryAddWithoutValidation(
                    "Content-Type",

                    mimeType);

                form.Add(
                    file,

                    "file",

                    SafeMultipartFilename(fileName));

                return new HttpRequestMessage(
                    HttpMethod.Post,

                    $"api/sessions/{sessionId:D}/attachments")

                {
                    Content = form,
                };
            }

            using ArcanumAuthenticatedHttpResponse sent =
                await ArcanumAuthenticatedHttpSender.SendAsync(
                    client,
                    credentialLease,
                    CreateRequest,
                    HttpCompletionOption.ResponseHeadersRead,
                    canReplayAfterUnauthorized: initialPosition is not null,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!sent.IsAuthenticated)
            {
                return Result<SessionAttachmentDto>.Failure(
                    ArcanumApiCredentialFailureMapper.ToError(sent.Credentials));
            }

            HttpResponseMessage response = sent.Response!;

            byte[]? responseBytes = await TryReadCappedContentAsync(
                    response.Content,

                    MaxResponseBytes,

                    cancellationToken)

                .ConfigureAwait(false);

            if (responseBytes is null)

            {
                return Result<SessionAttachmentDto>.Failure(ResponseTooLargeError);
            }

            ApiResponse<SessionAttachmentDto>? envelope = TryDeserialize(
                responseBytes,

                ArcanumJsonContext.Default.ApiResponseSessionAttachmentDto);

            if (response.IsSuccessStatusCode

                && envelope is { IsSuccess: true, Data: not null })

            {
                return Result<SessionAttachmentDto>.Success(envelope.Data);
            }

            if (envelope?.Error is { } error)

            {
                return Result<SessionAttachmentDto>.Failure(error);
            }

            return Result<SessionAttachmentDto>.Failure(
                new Error(
                    "Api.HttpError",

                    $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)

        {
            throw;
        }
        catch (OperationCanceledException)

        {
            return Result<SessionAttachmentDto>.Failure(RequestTimeoutError);
        }
        catch (HttpRequestException)

        {
            return Result<SessionAttachmentDto>.Failure(RequestUnreachableError);
        }
        catch (IOException)

        {
            return Result<SessionAttachmentDto>.Failure(RequestDisconnectedError);
        }
    }

    public Task<Result<SessionAttachmentDto>> CreateSessionAttachmentReferenceAsync(
        Guid sessionId,

        CreateSessionAttachmentReferenceRequest request,

        CancellationToken cancellationToken = default)

    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request,

            ArcanumJsonContext.Default.CreateSessionAttachmentReferenceRequest);

        return SendRequestAsync(
            HttpMethod.Post,

            $"api/sessions/{sessionId:D}/attachments/reference",

            json,

            JsonUtf8ContentType,

            ArcanumJsonContext.Default.ApiResponseSessionAttachmentDto,

            cancellationToken);
    }

    public async Task<Result<long>> DownloadSessionAttachmentAsync(
        Guid sessionId,

        Guid attachmentId,

        string destinationPath,

        bool overwrite,

        CancellationToken cancellationToken = default)

    {
        string temporaryPath = string.Empty;

        try

        {
            string fullDestination = Path.GetFullPath(destinationPath);

            string directory = Path.GetDirectoryName(fullDestination)

                ?? throw new IOException("The attachment export destination has no parent directory.");

            Directory.CreateDirectory(directory);

            temporaryPath = Path.Combine(
                directory,

                $".{Path.GetFileName(fullDestination)}.{Guid.NewGuid():N}.download");

            HttpClient client = httpClientFactory.CreateClient(StreamingHttpClientName);

            using ArcanumAuthenticatedHttpResponse sent =
                await ArcanumAuthenticatedHttpSender.SendAsync(
                    client,
                    credentialLease,
                    () => new HttpRequestMessage(
                        HttpMethod.Get,
                        $"api/sessions/{sessionId:D}/attachments/{attachmentId:D}/content"),
                    HttpCompletionOption.ResponseHeadersRead,
                    canReplayAfterUnauthorized: true,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!sent.IsAuthenticated)
            {
                return Result<long>.Failure(
                    ArcanumApiCredentialFailureMapper.ToError(sent.Credentials));
            }

            HttpResponseMessage response = sent.Response!;

            if (!response.IsSuccessStatusCode)

            {
                byte[]? errorBytes = await TryReadCappedContentAsync(
                        response.Content,

                        MaxResponseBytes,

                        cancellationToken)

                    .ConfigureAwait(false);

                ApiResponse<SessionAttachmentDto>? envelope = errorBytes is null

                    ? null

                    : TryDeserialize(
                        errorBytes,

                        ArcanumJsonContext.Default.ApiResponseSessionAttachmentDto);

                return Result<long>.Failure(
                    envelope?.Error

                    ?? new Error(
                        "Api.HttpError",

                        $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}"));
            }

            await using Stream network = await response.Content

                .ReadAsStreamAsync(cancellationToken)

                .ConfigureAwait(false);

            long byteCount = 0;

            // The staging file holds decrypted content, so it is owner-only before the first byte is
            // written, like the file and batch download staging file, not created with the umask's
            // permissions and narrowed after the move.
            await using (FileStream destination = SecureFilePermissions.CreateOwnerOnlyTempFile(temporaryPath))

            {
                byte[] buffer = new byte[81_920];

                int read;

                while ((read = await network

                           .ReadAsync(buffer, cancellationToken)

                           .ConfigureAwait(false)) > 0)

                {
                    await destination

                        .WriteAsync(
                            buffer.AsMemory(0, read),

                            cancellationToken)

                        .ConfigureAwait(false);

                    byteCount += read;
                }

                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryPath, fullDestination, overwrite);

            temporaryPath = string.Empty;

            return Result<long>.Success(byteCount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)

        {
            throw;
        }
        catch (OperationCanceledException)

        {
            return Result<long>.Failure(RequestTimeoutError);
        }
        catch (HttpRequestException)

        {
            return Result<long>.Failure(RequestUnreachableError);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)

        {
            return Result<long>.Failure(
                new Error(
                    "Attachment.ExportFailed",

                    "The attachment export could not be written safely."));
        }
        finally

        {
            if (!string.IsNullOrEmpty(temporaryPath))

            {
                try

                {
                    File.Delete(temporaryPath);
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)

                {
                }
            }
        }
    }

    private static string SafeMultipartFilename(string fileName)

    {
        string leaf = Path.GetFileName(fileName.Replace('\\', '/'));

        if (string.IsNullOrWhiteSpace(leaf)

            || leaf is "." or "..")

        {
            return "attachment.bin";
        }

        return new string(leaf

            .Select(character => character is '\r' or '\n' or '"'

                ? '_'

                : character)

            .ToArray());
    }

    public Task<Result<AttachmentRefreshEvent>> RefreshSessionAttachmentAsync(
        Guid sessionId,

        Guid attachmentId,

        CancellationToken cancellationToken = default) =>

        SendRequestAsync(
            HttpMethod.Post,

            $"api/sessions/{sessionId:D}/attachments/{attachmentId:D}/refresh",

            null,

            null,

            ArcanumJsonContext.Default.ApiResponseAttachmentRefreshEvent,

            cancellationToken);

    public Task<Result<SessionContextPinDto[]>> GetSessionContextPinsAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            HttpMethod.Get,
            $"api/sessions/{sessionId:D}/context-pins",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSessionContextPinDtoArray,
            cancellationToken);

    public Task<Result<SessionContextPinDto>> CreateSessionContextPinAsync(
        Guid sessionId,
        CreateSessionContextPinRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request, ArcanumJsonContext.Default.CreateSessionContextPinRequest);
        return SendRequestAsync(
            HttpMethod.Post,
            $"api/sessions/{sessionId:D}/context-pins",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSessionContextPinDto,
            cancellationToken);
    }

    public async Task<Result> DeleteSessionContextPinAsync(
        Guid sessionId,
        Guid pinId,
        CancellationToken cancellationToken = default)
    {
        Result<bool> result = await SendRequestAsync(
            HttpMethod.Delete,
            $"api/sessions/{sessionId:D}/context-pins/{pinId:D}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            static (response, _, envelope) =>
            {
                if ((int)response.StatusCode == 204)
                {
                    return Result<bool>.Success(true);
                }

                return Result<bool>.Failure(envelope?.Error
                    ?? new Error("ContextPin.NotFound", "Context pin was not found."));
            },
            cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
    }

    public async Task<Result> ArchiveSessionAsync(Guid id, CancellationToken cancellationToken = default)
    {
        Result<bool> result = await SendRequestAsync(
            HttpMethod.Delete,
            $"api/sessions/{id:D}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            static (response, _, envelope) =>
            {
                if ((int)response.StatusCode == 204)
                {
                    return Result<bool>.Success(true);
                }

                if ((int)response.StatusCode == 404)
                {
                    if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                    {
                        return Result<bool>.Failure(envelope.Error.Value);
                    }

                    return Result<bool>.Failure(
                        new Error(ErrorCodes.Session.NotFound, "No session exists with that id."));
                }

                if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<bool>.Failure(envelope.Error.Value);
                }

                string fallback = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                return Result<bool>.Failure(new Error("Api.HttpError", fallback));
            },
            cancellationToken).ConfigureAwait(false);

        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
    }

    public async Task<Result<SessionExportResult>> ExportSessionAsync(
        Guid id,
        SessionExportFormat format,
        CancellationToken cancellationToken = default)
    {
        string formatValue = format == SessionExportFormat.Markdown ? "markdown" : "json";

        return await SendRequestAsync(
            HttpMethod.Get,
            $"api/sessions/{id:D}/export?format={formatValue}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSessionExportResult,
            static (response, _, envelope) =>
            {
                if (response.IsSuccessStatusCode)
                {
                    if (envelope is null)
                    {
                        return Result<SessionExportResult>.Failure(InvalidResponseError);
                    }

                    if (!envelope.IsSuccess)
                    {
                        Error err = envelope.Error ?? ApiRequestFailedError;

                        return Result<SessionExportResult>.Failure(err);
                    }

                    if (envelope.Data is null)
                    {
                        return Result<SessionExportResult>.Failure(
                            new Error("Api.InvalidResponse", "Session export payload was empty."));
                    }

                    return Result<SessionExportResult>.Success(envelope.Data);
                }

                if ((int)response.StatusCode == 404)
                {
                    if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                    {
                        return Result<SessionExportResult>.Failure(envelope.Error.Value);
                    }

                    return Result<SessionExportResult>.Failure(
                        new Error(ErrorCodes.Session.NotFound, "No session exists with that id."));
                }

                if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<SessionExportResult>.Failure(envelope.Error.Value);
                }

                string fallback = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                return Result<SessionExportResult>.Failure(new Error("Api.HttpError", fallback));
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task<Result<CompactResult>> CompactSessionAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            HttpMethod.Post,
            $"api/sessions/{id:D}/compact",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseCompactResult,
            cancellationToken,
            StreamingHttpClientName);

    public Task<Result> DeleteSessionEntryAsync(
        Guid sessionId,
        Guid entryId,
        CancellationToken cancellationToken = default) =>
        SendSessionEntryMutationAsync(
            HttpMethod.Delete,
            $"api/sessions/{sessionId:D}/entries/{entryId:D}",
            cancellationToken);

    public Task<Result> PinSessionEntryAsync(
        Guid sessionId,
        Guid entryId,
        CancellationToken cancellationToken = default) =>
        SendSessionEntryMutationAsync(
            HttpMethod.Post,
            $"api/sessions/{sessionId:D}/entries/{entryId:D}/pin",
            cancellationToken);

    public Task<Result> UnpinSessionEntryAsync(
        Guid sessionId,
        Guid entryId,
        CancellationToken cancellationToken = default) =>
        SendSessionEntryMutationAsync(
            HttpMethod.Delete,
            $"api/sessions/{sessionId:D}/entries/{entryId:D}/pin",
            cancellationToken);

    private async Task<Result> SendSessionEntryMutationAsync(
        HttpMethod method,
        string path,
        CancellationToken cancellationToken)
    {
        Result<bool> result = await SendRequestAsync(
            method,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            static (response, _, envelope) =>
            {
                if ((int)response.StatusCode == 204)
                {
                    return Result<bool>.Success(true);
                }

                if (response.IsSuccessStatusCode && envelope is { IsSuccess: true })
                {
                    return Result<bool>.Success(true);
                }

                if (envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<bool>.Failure(envelope.Error.Value);
                }

                return Result<bool>.Failure(
                    new Error("Api.HttpError", $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}"));
            },
            cancellationToken).ConfigureAwait(false);

        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
    }

    public IAsyncEnumerable<IntelligenceEvent> AskStreamAsync(
        PingRequest body,
        CancellationToken cancellationToken = default) =>
        AskStreamAsync(body, null, null, cancellationToken);

    internal async IAsyncEnumerable<IntelligenceEvent> AskStreamAsync(
        PingRequest body,
        Guid? submissionId,
        Action<Guid>? onWorkId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        HttpClient client = httpClientFactory.CreateClient(StreamingHttpClientName);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, ArcanumJsonContext.Default.PingRequest);

        HttpResponseMessage? response = null;

        ArcanumAuthenticatedHttpResponse? sent = null;

        string? sendErrorMessage = null;

        try
        {
            sent = await ArcanumAuthenticatedHttpSender.SendAsync(
                    client,
                    credentialLease,
                    () =>
                    {
                        HttpRequestMessage request = new(
                            HttpMethod.Post,
                            "api/intelligence/ping-stream")
                        {
                            Content = new ByteArrayContent(json),
                        };

                        request.Content.Headers.ContentType = JsonUtf8ContentType;

                        if (submissionId is { } id)
                        {
                            request.Headers.Add(ArcanumApiHeaders.InferenceSubmissionId, id.ToString("D"));
                        }

                        return request;
                    },
                    HttpCompletionOption.ResponseHeadersRead,
                    canReplayAfterUnauthorized: true,
                    cancellationToken)
                .ConfigureAwait(false);

            response = sent.Response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            sendErrorMessage = StreamTimeoutMessage;
        }
        catch (HttpRequestException)
        {
            sendErrorMessage = StreamUnreachableMessage;
        }

        if (sendErrorMessage is not null || response is null)
        {
            string? credentialError = sent is { IsAuthenticated: false }
                ? ArcanumApiCredentialFailureMapper.ToError(sent.Credentials).Message
                : null;

            sent?.Dispose();

            yield return new IntelligenceEvent(
                IntelligenceEventType.Error,
                sendErrorMessage
                    ?? credentialError
                    ?? StreamUnreachableMessage);

            yield break;
        }

        using (sent)
        {
            if (onWorkId is not null
                && response.Headers.TryGetValues(ArcanumApiHeaders.InferenceWorkId, out IEnumerable<string>? values)
                && values.Take(2).ToArray() is [string id]
                && Guid.TryParseExact(id, "D", out Guid workId)
                && workId != Guid.Empty)
            {
                onWorkId(workId);
            }

            if (!response.IsSuccessStatusCode)
            {
                (byte[]? responseBytes, string? bodyReadError) = await TryReadStreamErrorBodyAsync(response.Content, cancellationToken)
                    .ConfigureAwait(false);

                if (bodyReadError is not null)
                {
                    yield return new IntelligenceEvent(IntelligenceEventType.Error, bodyReadError);

                    yield break;
                }

                ApiResponse<string>? envelope = responseBytes is null
                    ? null
                    : TryDeserialize(responseBytes, ArcanumJsonContext.Default.ApiResponseString);

                string message;

                if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                {
                    message = FormatApiError(envelope.Error.Value);
                }
                else
                {
                    message = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
                }

                yield return new IntelligenceEvent(IntelligenceEventType.Error, message, envelope?.Error?.Code);

                yield break;
            }

            Stream? responseStream = null;

            string? openStreamError = null;

            try
            {
                responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                openStreamError = TryMapStreamReadFailure(ex, cancellationToken);

                if (openStreamError is null)
                {
                    throw;
                }
            }

            if (openStreamError is not null)
            {
                yield return new IntelligenceEvent(IntelligenceEventType.Error, openStreamError);

                yield break;
            }

            await using (responseStream!)
            {
                Stream openedStream = responseStream!;

                using StreamingTextReader streamReader = new(openedStream, Encoding.UTF8);

                BoundedLineReader lineReader = new(streamReader, MaxStreamLineLength);

                while (true)
                {
                    BoundedLine? read = null;

                    string? readError = null;

                    try
                    {
                        read = await lineReader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        readError = TryMapStreamReadFailure(ex, cancellationToken);

                        if (readError is null)
                        {
                            throw;
                        }
                    }

                    if (readError is not null)
                    {
                        yield return new IntelligenceEvent(IntelligenceEventType.Error, readError);

                        yield break;
                    }

                    if (read is not { } bounded)
                    {
                        break;
                    }

                    if (bounded.TooLong)
                    {
                        yield return new IntelligenceEvent(
                            IntelligenceEventType.Status,
                            BoundedLineReader.DescribeOversizedLine(MaxStreamLineLength));

                        continue;
                    }

                    string line = bounded.Text;

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    byte[] utf8Line = Encoding.UTF8.GetBytes(line);
                    IntelligenceEventDiscriminatorResult discriminator =
                        IntelligenceEventDiscriminator.InspectAndNormalize(utf8Line);
                    if (discriminator == IntelligenceEventDiscriminatorResult.Unknown)
                    {
                        continue;
                    }

                    IntelligenceEvent? item;
                    bool malformed = discriminator == IntelligenceEventDiscriminatorResult.Malformed;

                    if (!malformed)
                    {
                        try
                        {
                            item = JsonSerializer.Deserialize(
                                utf8Line,
                                ArcanumJsonContext.Default.IntelligenceEvent);
                        }
                        catch (JsonException)
                        {
                            item = null;
                            malformed = true;
                        }
                    }
                    else
                    {
                        item = null;
                    }

                    if (malformed)
                    {
                        yield return new IntelligenceEvent(
                            IntelligenceEventType.Status,
                            "Malformed data received from server. Skipping frame.");

                        continue;
                    }

                    if (item is not null)
                    {
                        yield return item;
                    }
                }
            }
        }
    }

    public async Task<Result<List<LoreDto>>> ListLoreAsync(CancellationToken cancellationToken = default)
    {
        List<LoreDto> all = [];

        int offset = 0;

        bool hasMore;

        do
        {
            Result<ListPageResult<LoreDto>> pageResult = await SendRequestAsync(
                HttpMethod.Get,
                $"api/lore?limit=1000&offset={offset}",
                null,
                null,
                ArcanumJsonContext.Default.ApiResponseListPageResultLoreDto,
                static envelope => Result<ListPageResult<LoreDto>>.Success(
                    envelope.Data ?? new ListPageResult<LoreDto>([], false)),
                cancellationToken).ConfigureAwait(false);

            if (!pageResult.IsSuccess)
            {
                return Result<List<LoreDto>>.Failure(pageResult.Error);
            }

            ListPageResult<LoreDto> page = pageResult.Value!;

            all.AddRange(page.Items);

            hasMore = page.HasMore;

            if (hasMore)
            {
                int nextOffset;

                try
                {
                    nextOffset = page.NextOffset
                        ?? checked(offset + page.Items.Length);
                }
                catch (OverflowException)
                {
                    return Result<List<LoreDto>>.Failure(new Error(
                        "Api.PaginationInvalidCursor",
                        "The lore service returned a continuation offset outside the protocol range. No results were discarded; retry after repairing or upgrading the service."));
                }

                if (nextOffset <= offset)
                {
                    return Result<List<LoreDto>>.Failure(new Error(
                        "Api.PaginationNoProgress",
                        $"The lore service returned non-advancing offset {nextOffset} after {offset}. {all.Count} results remain available in this response state; retry after repairing or upgrading the service."));
                }

                offset = nextOffset;
            }
        }

        while (hasMore);

        return Result<List<LoreDto>>.Success(all);
    }

    public async Task<Result<LoreDto>> GetLoreAsync(string key, CancellationToken cancellationToken = default)
    {
        string encoded = Uri.EscapeDataString(key);

        return await SendRequestAsync(
            HttpMethod.Get,
            $"api/lore/entries/by-key?key={encoded}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseLoreDto,
            static (response, _, envelope) =>
            {
                if (response.IsSuccessStatusCode)
                {
                    if (envelope is null)
                    {
                        return Result<LoreDto>.Failure(InvalidResponseError);
                    }

                    if (!envelope.IsSuccess)
                    {
                        Error err = envelope.Error ?? ApiRequestFailedError;

                        return Result<LoreDto>.Failure(err);
                    }

                    if (envelope.Data is null)
                    {
                        return Result<LoreDto>.Failure(
                            new Error("Api.InvalidResponse", "Lore payload was empty."));
                    }

                    return Result<LoreDto>.Success(envelope.Data);
                }

                if ((int)response.StatusCode == 404)
                {
                    if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                    {
                        return Result<LoreDto>.Failure(envelope.Error.Value);
                    }

                    return Result<LoreDto>.Failure(
                        new Error(ErrorCodes.Grimoire.LoreNotFound, "No lore exists with that key."));
                }

                if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<LoreDto>.Failure(envelope.Error.Value);
                }

                string fallback = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                return Result<LoreDto>.Failure(new Error("Api.HttpError", fallback));
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<LoreDto>> UpsertLoreAsync(
        string key,
        string value,
        CancellationToken cancellationToken = default)
    {
        UpsertLoreRequest body = new(key, value);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, ArcanumJsonContext.Default.UpsertLoreRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/lore",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseLoreDto,
            static envelope => envelope.Data is null
                ? Result<LoreDto>.Failure(new Error("Api.InvalidResponse", "Lore payload was empty."))
                : Result<LoreDto>.Success(envelope.Data),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<bool>> DeleteLoreAsync(string key, CancellationToken cancellationToken = default)
    {
        string encoded = Uri.EscapeDataString(key);

        return await SendRequestAsync(
            HttpMethod.Delete,
            $"api/lore/entries/by-key?key={encoded}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            static (response, _, envelope) =>
            {
                if ((int)response.StatusCode == 404)
                {
                    if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                    {
                        return Result<bool>.Failure(envelope.Error.Value);
                    }

                    return Result<bool>.Failure(
                        new Error(ErrorCodes.Grimoire.LoreNotFound, "No lore exists with that key."));
                }

                if (response.IsSuccessStatusCode)
                {
                    if (envelope is null)
                    {
                        return Result<bool>.Failure(InvalidResponseError);
                    }

                    if (!envelope.IsSuccess)
                    {
                        Error err = envelope.Error ?? ApiRequestFailedError;

                        return Result<bool>.Failure(err);
                    }

                    if (envelope.Data != true)
                    {
                        return Result<bool>.Failure(
                            new Error("Api.InvalidResponse", "Expected delete-lore success envelope with data true."));
                    }

                    return Result<bool>.Success(true);
                }

                if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<bool>.Failure(envelope.Error.Value);
                }

                string fallback = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                return Result<bool>.Failure(new Error("Api.HttpError", fallback));
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<UnseenServantJobStatusDto[]>> GetDaemonJobsAsync(CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            "api/unseen-servant/jobs",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseUnseenServantJobStatusDtoArray,
            static envelope => Result<UnseenServantJobStatusDto[]>.Success(envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<UnseenServantJobStatusDto>> AdjustDaemonJobInitiativeAsync(
        string jobName,
        int intervalMinutes,
        CancellationToken cancellationToken = default)
    {
        string encoded = Uri.EscapeDataString(jobName);

        AdjustInitiativeRequestDto body = new(intervalMinutes);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, ArcanumJsonContext.Default.AdjustInitiativeRequestDto);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/unseen-servant/jobs/{encoded}/initiative",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseUnseenServantJobStatusDto,
            static envelope => envelope.Data is null
                ? Result<UnseenServantJobStatusDto>.Failure(new Error("Api.InvalidResponse", "Daemon job status payload was empty."))
                : Result<UnseenServantJobStatusDto>.Success(envelope.Data),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<bool>> SendCommLinkAlertAsync(
        CommLinkMessageRequestDto body,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body, ArcanumJsonContext.Default.CommLinkMessageRequestDto);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/commlink/send",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            static envelope => envelope.Data == true
                ? Result<bool>.Success(true)
                : Result<bool>.Failure(new Error("Api.InvalidResponse", "Comm Link alert was not accepted by the API.")),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the running host to shut down. The host acknowledges before stopping Kestrel, so a
    /// success here means the request was accepted, not that the process has already exited.
    /// </summary>
    public async Task<Result<bool>> QuitServerAsync(CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Post,
            "api/server/quit",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            cancellationToken).ConfigureAwait(false);
    }

    // W4.1: include the error Code (not just the Message) when surfacing a pre-stream HTTP error
    // envelope, so the CLI shows the same "{code}: {message}" detail as in-band stream error events.
    private static string FormatApiError(Error error) =>
        string.IsNullOrEmpty(error.Code) ? error.Message : $"{error.Code}: {error.Message}";

    private async Task<Result<T>> GetApiAsync<T>(
        string path,
        JsonTypeInfo<ApiResponse<T>> responseTypeInfo,
        CancellationToken cancellationToken)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            responseTypeInfo,
            static (response, _, envelope) =>
            {
                if (envelope is { IsSuccess: true, Data: not null })
                {
                    return Result<T>.Success(envelope.Data);
                }

                if (envelope is { IsSuccess: false, Error: not null })
                {
                    return Result<T>.Failure(envelope.Error.Value);
                }

                return Result<T>.Failure(new Error("Api.HttpError", $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}"));
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static Func<HttpResponseMessage, byte[], ApiResponse<bool>?, Result<bool>> NoContentOrEnvelopeError() =>
        static (response, _, envelope) =>
        {
            if ((int)response.StatusCode == 204)
            {
                return Result<bool>.Success(true);
            }

            if (envelope is not null && envelope is { IsSuccess: false, Error: not null })
            {
                return Result<bool>.Failure(envelope.Error.Value);
            }

            string fallback = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

            return Result<bool>.Failure(new Error("Api.HttpError", fallback));
        };

    private async Task<Result> DeleteReturningNoContentAsync(string relativePath, CancellationToken cancellationToken)
    {
        Result<bool> result = await SendRequestAsync(
            HttpMethod.Delete,
            relativePath,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            NoContentOrEnvelopeError(),
            cancellationToken).ConfigureAwait(false);

        return result.IsSuccess ? Result.Success() : Result.Failure(result.Error);
    }

    #region Campaign (Tower)

    public async Task<Result<ListPageResult<CampaignDto>>> GetCampaignsAsync(
        WorkspaceType? type = null,
        CancellationToken cancellationToken = default)
    {
        return await GetCampaignsPageAsync(type, null, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<ListPageResult<CampaignDto>>> GetCampaignsPageAsync(
        WorkspaceType? type = null,
        int? limit = null,
        int? offset = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            "api/campaigns",
            ("type", type?.ToString()),
            ("limit", limit?.ToString(CultureInfo.InvariantCulture)),
            ("offset", offset?.ToString(CultureInfo.InvariantCulture)));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseListPageResultCampaignDto,
            static envelope => Result<ListPageResult<CampaignDto>>.Success(
                envelope.Data ?? new ListPageResult<CampaignDto>([], false)),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<CampaignDto>> GetCampaignAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            $"api/campaigns/{id:D}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseCampaignDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<CampaignDto>> CreateCampaignAsync(
        RegisterCampaignRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.RegisterCampaignRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/campaigns",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseCampaignDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<CampaignDto>> UpdateCampaignAsync(
        Guid id,
        UpdateCampaignRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.UpdateCampaignRequest);

        return await SendRequestAsync(
            HttpMethod.Put,
            $"api/campaigns/{id:D}",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseCampaignDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> DeleteCampaignAsync(Guid id, CancellationToken cancellationToken = default) =>
        await DeleteReturningNoContentAsync($"api/campaigns/{id:D}", cancellationToken).ConfigureAwait(false);

    public async Task<Result<CampaignExportDto>> ExportCampaignAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/campaigns/{id:D}/export",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseCampaignExportDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<CampaignImportResultDto>> ImportCampaignAsync(
        Guid id,
        CampaignImportRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.CampaignImportRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/campaigns/{id:D}/import",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseCampaignImportResultDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<CodexContentDto>> GetCampaignCodexAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            $"api/campaigns/{id:D}/codex",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseCodexContentDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<CodexContentDto>> PutCampaignCodexAsync(
        Guid id,
        string content,
        CancellationToken cancellationToken = default)
    {
        CodexPutRequest request = new(content);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.CodexPutRequest);

        return await SendRequestAsync(
            HttpMethod.Put,
            $"api/campaigns/{id:D}/codex",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseCodexContentDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> DeleteCampaignCodexAsync(Guid id, CancellationToken cancellationToken = default) =>
        await DeleteReturningNoContentAsync($"api/campaigns/{id:D}/codex", cancellationToken).ConfigureAwait(false);

    public async Task<Result<SpellSummary[]>> GetCampaignSpellsAsync(
        Guid campaignId,
        string? q = null,
        string? tag = null,
        string? tool = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            $"api/campaigns/{campaignId:D}/spells",
            ("q", q),
            ("tag", tag),
            ("tool", tool));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSpellSummaryArray,
            static envelope => Result<SpellSummary[]>.Success(envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<ListPageResult<PromptSummaryDto>>> GetCampaignPromptsAsync(
        Guid campaignId,
        string? q = null,
        string? tag = null,
        int? offset = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            $"api/campaigns/{campaignId:D}/prompts",
            ("q", q),
            ("tag", tag),
            ("offset", offset?.ToString(CultureInfo.InvariantCulture)));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseListPageResultPromptSummaryDto,
            static envelope => Result<ListPageResult<PromptSummaryDto>>.Success(
                envelope.Data ?? new ListPageResult<PromptSummaryDto>([], false)),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SessionQueryResult>> GetCampaignSessionsAsync(
        Guid campaignId,
        string? status = null,
        string? search = null,
        int? limit = null,
        DateTimeOffset? beforeUpdatedAt = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            $"api/campaigns/{campaignId:D}/sessions",
            ("status", status),
            ("search", search),
            ("limit", limit?.ToString(CultureInfo.InvariantCulture)),
            ("beforeUpdatedAt", beforeUpdatedAt?.ToString("O")));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSessionQueryResult,
            static envelope => Result<SessionQueryResult>.Success(
                envelope.Data ?? new SessionQueryResult([], null, false)),
            cancellationToken).ConfigureAwait(false);
    }

    #endregion

    #region Configuration

    public Task<Result<ArcanumSettings>> GetConfigurationAsync(
        CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            HttpMethod.Get,
            "api/config",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseArcanumSettings,
            cancellationToken);

    public Task<Result<bool>> ValidateConfigurationAsync(
        ArcanumSettings settings,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            settings,
            ArcanumJsonContext.Default.ArcanumSettings);

        return SendRequestAsync(
            HttpMethod.Post,
            "api/config/validate",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            cancellationToken);
    }

    public Task<Result<bool>> UpdateConfigurationAsync(
        ArcanumSettings settings,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            settings,
            ArcanumJsonContext.Default.ArcanumSettings);

        return SendRequestAsync(
            HttpMethod.Put,
            "api/config",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            cancellationToken);
    }

    public async Task<Result<ModelInfoDto[]>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            "api/models",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseModelInfoDtoArray,
            static envelope => Result<ModelInfoDto[]>.Success(envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<ProviderInfoDto[]>> GetProvidersAsync(CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            "api/providers",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseProviderInfoDtoArray,
            static envelope => Result<ProviderInfoDto[]>.Success(envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a Familiar provider's CLI is installed and signed in. Read-only and non-billable: the
    /// host asks the CLI for its own status, never for a completion.
    /// </summary>
    public Task<Result<FamiliarProbeResult>> GetFamiliarProbeAsync(
        string providerName,
        CancellationToken cancellationToken = default) =>
        SendRequestAsync(
            HttpMethod.Get,
            $"api/providers/{Uri.EscapeDataString(providerName)}/familiar-probe",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseFamiliarProbeResult,
            cancellationToken);

    #endregion

    #region Spell (Tower)

    public async Task<Result<SpellSummary[]>> GetSpellsAsync(
        string? workspace = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString("api/spells", ("workspace", workspace));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSpellSummaryArray,
            static envelope => Result<SpellSummary[]>.Success(envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SpellCatalogPage>> GetSpellCatalogPageAsync(
        string? workspace = null,
        string? cursor = null,
        string? query = null,
        string? tag = null,
        string? tool = null,
        SpellSource? source = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            "api/spells",
            ("paged", "true"),
            ("workspace", workspace),
            ("cursor", cursor),
            ("q", query),
            ("tag", tag),
            ("tool", tool),
            ("source", source?.ToString()));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSpellCatalogPage,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SpellDetail>> GetSpellAsync(
        string name,
        string? workspace = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString($"api/spells/{Uri.EscapeDataString(name)}", ("workspace", workspace));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSpellDetail,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<bool>> CreateSpellAsync(
        CreateSpellRequest request,
        string workspace,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.CreateSpellRequest);

        string path = BuildQueryString("api/spells", ("workspace", workspace));

        return await SendRequestAsync(
            HttpMethod.Post,
            path,
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<bool>> UpdateSpellAsync(
        string name,
        UpdateSpellRequest request,
        string workspace,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.UpdateSpellRequest);

        string path = BuildQueryString($"api/spells/{Uri.EscapeDataString(name)}", ("workspace", workspace));

        return await SendRequestAsync(
            HttpMethod.Put,
            path,
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseBoolean,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> DeleteSpellAsync(
        string name,
        string workspace,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString($"api/spells/{Uri.EscapeDataString(name)}", ("workspace", workspace));

        return await DeleteReturningNoContentAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SpellSummary[]>> SearchSpellsAsync(
        string? q = null,
        string? tag = null,
        string? tool = null,
        SpellSource? source = null,
        Guid? campaignId = null,
        string? workspace = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            "api/spells/search",
            ("q", q),
            ("tag", tag),
            ("tool", tool),
            ("source", source?.ToString()),
            ("campaignId", campaignId?.ToString("D")),
            ("workspace", workspace));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSpellSummaryArray,
            static envelope => Result<SpellSummary[]>.Success(envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SpellValidationResultDto>> ValidateSpellAsync(
        string name,
        string? workspace = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString($"api/spells/{Uri.EscapeDataString(name)}/validate", ("workspace", workspace));

        return await SendRequestAsync(
            HttpMethod.Post,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSpellValidationResultDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<PromptResponseDto>> ExecuteSpellAsync(
        string name,
        SpellExecuteRequest request,
        string? workspace = null,
        string? version = null,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.SpellExecuteRequest);

        string path = BuildQueryString(
            $"api/spells/{Uri.EscapeDataString(name)}/execute",
            ("workspace", workspace),
            ("version", version));

        return await SendRequestAsync(
            HttpMethod.Post,
            path,
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponsePromptResponseDto,
            cancellationToken,
            StreamingHttpClientName).ConfigureAwait(false);
    }

    public async Task<Result<SpellVersionDto[]>> GetSpellVersionsAsync(
        string name,
        string? workspace = null,
        Guid? campaignId = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            $"api/spells/{Uri.EscapeDataString(name)}/versions",
            ("workspace", workspace),
            ("campaignId", campaignId?.ToString("D")));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSpellVersionDtoArray,
            static envelope => Result<SpellVersionDto[]>.Success(envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SpellExportDto>> ExportSpellAsync(
        string name,
        string? workspace = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString($"api/spells/{Uri.EscapeDataString(name)}/export", ("workspace", workspace));

        return await SendRequestAsync(
            HttpMethod.Post,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSpellExportDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SpellSummary>> ImportSpellAsync(
        SpellImportRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.SpellImportRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/spells/import",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSpellSummary,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SpellCastResult>> CastSpellAsync(
        string name,
        SpellCastRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.SpellCastRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/spells/{Uri.EscapeDataString(name)}/cast",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSpellCastResult,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SpellSummary>> CloneSpellAsync(
        string name,
        CloneSpellRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.CloneSpellRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/spells/{Uri.EscapeDataString(name)}/clone",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSpellSummary,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SpellVersionDto>> CreateSpellVersionAsync(
        string name,
        CreateSpellVersionRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.CreateSpellVersionRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/spells/{Uri.EscapeDataString(name)}/versions",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSpellVersionDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SpellVersionDto>> UpdateSpellVersionAsync(
        string name,
        string version,
        UpdateSpellVersionRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.UpdateSpellVersionRequest);

        return await SendRequestAsync(
            HttpMethod.Put,
            $"api/spells/{Uri.EscapeDataString(name)}/versions/{Uri.EscapeDataString(version)}",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSpellVersionDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SpellVersionDto>> ActivateSpellVersionAsync(
        string name,
        string version,
        ActivateSpellVersionRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.ActivateSpellVersionRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/spells/{Uri.EscapeDataString(name)}/versions/{Uri.EscapeDataString(version)}/activate",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSpellVersionDto,
            cancellationToken).ConfigureAwait(false);
    }

    #endregion

    #region Prompt (Tower)

    public async Task<Result<ListPageResult<PromptSummaryDto>>> GetPromptsAsync(
        Guid? campaignId = null,
        string? q = null,
        string? tag = null,
        int? limit = null,
        int? offset = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            "api/prompts",
            ("campaignId", campaignId?.ToString("D")),
            ("q", q),
            ("tag", tag),
            ("limit", limit?.ToString(CultureInfo.InvariantCulture)),
            ("offset", offset?.ToString(CultureInfo.InvariantCulture)));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseListPageResultPromptSummaryDto,
            static envelope => Result<ListPageResult<PromptSummaryDto>>.Success(
                envelope.Data ?? new ListPageResult<PromptSummaryDto>([], false)),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<PromptDetailDto>> GetPromptAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            $"api/prompts/{id:D}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponsePromptDetailDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<PromptVersionDto[]>> GetPromptVersionsByNameAsync(
        string name,
        Guid? campaignId = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            $"api/prompts/by-name/{Uri.EscapeDataString(name)}/versions",
            ("campaignId", campaignId?.ToString("D")));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponsePromptVersionDtoArray,
            static envelope => Result<PromptVersionDto[]>.Success(envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<PromptDetailDto>> CreatePromptAsync(
        CreatePromptRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.CreatePromptRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/prompts",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponsePromptDetailDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<PromptDetailDto>> UpdatePromptAsync(
        Guid id,
        UpdatePromptRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.UpdatePromptRequest);

        return await SendRequestAsync(
            HttpMethod.Put,
            $"api/prompts/{id:D}",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponsePromptDetailDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> DeletePromptAsync(Guid id, CancellationToken cancellationToken = default) =>
        await DeleteReturningNoContentAsync($"api/prompts/{id:D}", cancellationToken).ConfigureAwait(false);

    public async Task<Result<PromptRenderResultDto>> RenderPromptAsync(
        Guid id,
        Dictionary<string, string>? parameters,
        CancellationToken cancellationToken = default)
    {
        PromptRenderRequest request = new(parameters);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.PromptRenderRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/prompts/{id:D}/render",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponsePromptRenderResultDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<PromptTestResultDto>> TestPromptAsync(
        Guid id,
        TestPromptRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.TestPromptRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/prompts/{id:D}/test",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponsePromptTestResultDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<PromptResponseDto>> ExecutePromptAsync(
        Guid id,
        PromptExecuteRequest request,
        string? workspace = null,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.PromptExecuteRequest);

        string path = BuildQueryString($"api/prompts/{id:D}/execute", ("workspace", workspace));

        return await SendRequestAsync(
            HttpMethod.Post,
            path,
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponsePromptResponseDto,
            cancellationToken,
            StreamingHttpClientName).ConfigureAwait(false);
    }

    public async Task<Result<PromptExportDto>> ExportPromptAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/prompts/{id:D}/export",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponsePromptExportDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<PromptSummaryDto>> ImportPromptAsync(
        PromptImportRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.PromptImportRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/prompts/import",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponsePromptSummaryDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<PromptDetailDto>> ClonePromptAsync(
        Guid id,
        ClonePromptRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.ClonePromptRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/prompts/{id:D}/clone",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponsePromptDetailDto,
            cancellationToken).ConfigureAwait(false);
    }

    #endregion

    #region Ward

    public async Task<Result<WardDto[]>> GetWardsAsync(CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            "api/wards",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseWardDtoArray,
            static envelope => Result<WardDto[]>.Success(envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<WardDto>> GetWardAsync(string id, CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            $"api/wards/{Uri.EscapeDataString(id)}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseWardDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<WardResolutionDto>> ResolveWardAsync(
        string id,
        bool allow,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        ResolveWardRequest request = new(allow, reason);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.ResolveWardRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/wards/{Uri.EscapeDataString(id)}",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseWardResolutionDto,
            cancellationToken).ConfigureAwait(false);
    }

    #endregion

    #region The Proving Grounds

    public async Task<Result<TrialResult>> RunTrialAsync(Trial trial, CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(trial, ArcanumJsonContext.Default.Trial);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/proving-grounds/trials/run",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseTrialResult,
            cancellationToken,
            StreamingHttpClientName).ConfigureAwait(false);
    }

    #endregion

    #region Apprentice (Conclave)

    public async Task<Result<ListPageResult<ApprenticeSummaryDto>>> GetApprenticesAsync(
        Guid? campaignId = null,
        string? status = null,
        int? limit = null,
        DateTimeOffset? beforeUpdatedAt = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            "api/apprentices",
            ("campaignId", campaignId?.ToString("D")),
            ("status", status),
            ("limit", limit?.ToString(CultureInfo.InvariantCulture)),
            ("beforeUpdatedAt", beforeUpdatedAt?.ToString("O")));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseListPageResultApprenticeSummaryDto,
            static envelope => Result<ListPageResult<ApprenticeSummaryDto>>.Success(
                envelope.Data ?? new ListPageResult<ApprenticeSummaryDto>([], false)),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<ApprenticeDetailDto>> GetApprenticeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await SendRequestAsync(
            HttpMethod.Get,
            $"api/apprentices/{id:D}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseApprenticeDetailDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<ApprenticeDetailDto>> CreateApprenticeAsync(
        CreateApprenticeRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.CreateApprenticeRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/apprentices",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseApprenticeDetailDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> DeleteApprenticeAsync(Guid id, CancellationToken cancellationToken = default) =>
        await DeleteReturningNoContentAsync($"api/apprentices/{id:D}", cancellationToken).ConfigureAwait(false);

    private async Task<Result<string>> PostApprenticeLifecycleAsync(
        Guid id,
        string action,
        CancellationToken cancellationToken)
    {
        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/apprentices/{id:D}/{action}",
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseString,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<string>> StartApprenticeAsync(Guid id, CancellationToken cancellationToken = default) =>
        await PostApprenticeLifecycleAsync(id, "start", cancellationToken).ConfigureAwait(false);

    public async Task<Result<string>> PauseApprenticeAsync(Guid id, CancellationToken cancellationToken = default) =>
        await PostApprenticeLifecycleAsync(id, "pause", cancellationToken).ConfigureAwait(false);

    public async Task<Result<string>> ResumeApprenticeAsync(Guid id, CancellationToken cancellationToken = default) =>
        await PostApprenticeLifecycleAsync(id, "resume", cancellationToken).ConfigureAwait(false);

    public async Task<Result<string>> CancelApprenticeAsync(Guid id, CancellationToken cancellationToken = default) =>
        await PostApprenticeLifecycleAsync(id, "cancel", cancellationToken).ConfigureAwait(false);

    public async Task<Result<ApprenticeDetailDto>> ReweaveApprenticeAsync(
        Guid id,
        IReadOnlyList<PlanStep> steps,
        CancellationToken cancellationToken = default)
    {
        ReweaveApprenticeRequest request = new(steps);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.ReweaveApprenticeRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/apprentices/{id:D}/reweave",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseApprenticeDetailDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<string>> IntervereApprenticeAsync(
        Guid id,
        string guidance,
        CancellationToken cancellationToken = default)
    {
        InterveneApprenticeRequest request = new(guidance);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.InterveneApprenticeRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/apprentices/{id:D}/intervene",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseString,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<ApprenticeDetailDto>> CastApprenticeAsync(
        Guid id,
        string goal,
        string? name,
        CancellationToken cancellationToken = default)
    {
        CastApprenticeRequest request = new(goal, name);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.CastApprenticeRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            $"api/apprentices/{id:D}/cast",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseApprenticeDetailDto,
            cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<ChronicleFrame> StreamApprenticeChronicleAsync(
        Guid id,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        HttpClient client = httpClientFactory.CreateClient(StreamingHttpClientName);

        HttpResponseMessage? response = null;

        ArcanumAuthenticatedHttpResponse? sent = null;

        string? sendErrorMessage = null;

        try
        {
            sent = await ArcanumAuthenticatedHttpSender.SendAsync(
                    client,
                    credentialLease,
                    () => new HttpRequestMessage(
                        HttpMethod.Get,
                        $"api/apprentices/{id:D}/chronicle"),
                    HttpCompletionOption.ResponseHeadersRead,
                    canReplayAfterUnauthorized: true,
                    cancellationToken)
                .ConfigureAwait(false);

            response = sent.Response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            sendErrorMessage = StreamTimeoutMessage;
        }
        catch (HttpRequestException)
        {
            sendErrorMessage = StreamUnreachableMessage;
        }

        if (sendErrorMessage is not null || response is null)
        {
            string? credentialError = sent is { IsAuthenticated: false }
                ? ArcanumApiCredentialFailureMapper.ToError(sent.Credentials).Message
                : null;

            sent?.Dispose();

            yield return new ChronicleFrame(
                "error",
                null,
                sendErrorMessage
                    ?? credentialError
                    ?? StreamUnreachableMessage);

            yield break;
        }

        using (sent)
        {
            if (!response.IsSuccessStatusCode)
            {
                (byte[]? responseBytes, string? bodyReadError) = await TryReadStreamErrorBodyAsync(response.Content, cancellationToken)
                    .ConfigureAwait(false);

                if (bodyReadError is not null)
                {
                    yield return new ChronicleFrame("error", null, bodyReadError);

                    yield break;
                }

                ApiResponse<string>? envelope = responseBytes is null
                    ? null
                    : TryDeserialize(responseBytes, ArcanumJsonContext.Default.ApiResponseString);

                string message = envelope is { IsSuccess: false, Error: not null }
                    ? FormatApiError(envelope.Error.Value)
                    : $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                yield return new ChronicleFrame("error", null, message);

                yield break;
            }

            Stream? responseStream = null;

            string? openStreamError = null;

            try
            {
                responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                openStreamError = TryMapStreamReadFailure(ex, cancellationToken);

                if (openStreamError is null)
                {
                    throw;
                }
            }

            if (openStreamError is not null)
            {
                yield return new ChronicleFrame("error", null, openStreamError);

                yield break;
            }

            await using (responseStream!)
            {
                using StreamingTextReader streamReader = new(responseStream!, Encoding.UTF8);

                BoundedLineReader lineReader = new(streamReader, MaxStreamLineLength);

                while (true)
                {
                    BoundedLine? read = null;

                    string? readError = null;

                    try
                    {
                        read = await lineReader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        readError = TryMapStreamReadFailure(ex, cancellationToken);

                        if (readError is null)
                        {
                            throw;
                        }
                    }

                    if (readError is not null)
                    {
                        yield return new ChronicleFrame("error", null, readError);

                        yield break;
                    }

                    if (read is not { } bounded)
                    {
                        break;
                    }

                    if (bounded.TooLong)
                    {
                        yield return new ChronicleFrame(
                            "warning",
                            null,
                            BoundedLineReader.DescribeOversizedLine(MaxStreamLineLength));

                        continue;
                    }

                    string line = bounded.Text;

                    if (line.Length == 0 || line[0] == ':')
                    {
                        continue;
                    }

                    if (!line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string data = line[5..].TrimStart();

                    if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
                    {
                        yield break;
                    }

                    ChronicleFrame? frame = TryParseChronicleFrame(data);

                    if (frame is not null)
                    {
                        yield return frame;
                    }
                }
            }
        }
    }

    private static ChronicleFrame? TryParseChronicleFrame(string json)
    {
        try
        {
            ChronicleFrameWire? wire = JsonSerializer.Deserialize(json, ArcanumJsonContext.Default.ChronicleFrameWire);

            if (wire is null)
            {
                return null;
            }

            string type = string.IsNullOrEmpty(wire.Type) ? "unknown" : wire.Type;

            DateTimeOffset? timestamp = !string.IsNullOrEmpty(wire.Timestamp)
                && DateTimeOffset.TryParse(
                    wire.Timestamp,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out DateTimeOffset parsed)
                    ? parsed
                    : null;

            // First non-empty of these (in this priority order) wins, falling back to the frame type
            // itself — mirrors the server's own Chronicle event shapes, which use different property
            // names depending on event kind (a status update vs. a tool result vs. an error, etc.).
            string message = FirstNonEmpty(wire.Message, wire.Description, wire.Result, wire.Error, wire.Summary) ?? type;

            return new ChronicleFrame(type, timestamp, message);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (string? value in values)
        {
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        return null;
    }

    #endregion

    #region Saga (RAG Phase 4)

    public async Task<Result<SagaMemoryDto[]>> SagaListAsync(
        string? query = null,
        Guid? sessionId = null,
        int? limit = null,
        int? offset = null,
        CancellationToken cancellationToken = default)
    {
        string path = BuildQueryString(
            "api/saga",
            ("q", query),
            ("sessionId", sessionId?.ToString("D")),
            ("limit", limit?.ToString(CultureInfo.InvariantCulture)),
            ("offset", offset?.ToString(CultureInfo.InvariantCulture)));

        return await SendRequestAsync(
            HttpMethod.Get,
            path,
            null,
            null,
            ArcanumJsonContext.Default.ApiResponseSagaMemoryDtoArray,
            static envelope => Result<SagaMemoryDto[]>.Success(envelope.Data ?? []),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<SagaSearchResult>> SagaDivineAsync(
        SagaSearchRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.SagaSearchRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/saga/divine",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseSagaSearchResult,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> SagaDeleteAsync(string id, CancellationToken cancellationToken = default) =>
        await DeleteReturningNoContentAsync($"api/saga/{Uri.EscapeDataString(id)}", cancellationToken).ConfigureAwait(false);

    public async Task<Result<SagaStats>> SagaStatsAsync(CancellationToken cancellationToken = default)
    {
        return await GetApiAsync(
            "api/saga/stats",
            ArcanumJsonContext.Default.ApiResponseSagaStats,
            cancellationToken).ConfigureAwait(false);
    }

    #endregion

    #region Memory inspection

    public Task<Result<MemoryStatusDto>> GetMemoryStatusAsync(
        Guid? sessionId,
        CancellationToken cancellationToken = default) =>
        GetApiAsync(
            sessionId is null
                ? "api/memory/status"
                : $"api/memory/status/{sessionId.Value:D}",
            ArcanumJsonContext.Default.ApiResponseMemoryStatusDto,
            cancellationToken);

    public Task<Result<MemorySourcesDto>> GetMemorySourcesAsync(
        Guid? sessionId,
        CancellationToken cancellationToken = default) =>
        GetApiAsync(
            sessionId is null
                ? "api/memory/sources"
                : $"api/memory/sources/{sessionId.Value:D}",
            ArcanumJsonContext.Default.ApiResponseMemorySourcesDto,
            cancellationToken);

    public Task<Result<MemoryExplainDto>> ExplainMemoryAsync(
        Guid? sessionId,
        CancellationToken cancellationToken = default,
        string? sagaId = null,
        float? similarity = null)
    {
        string path = sessionId is null ? "api/memory/explain" : $"api/memory/explain/{sessionId.Value:D}";

        List<string> query = [];

        if (sagaId is not null) query.Add("sagaId=" + Uri.EscapeDataString(sagaId));

        if (similarity is { } reference) query.Add("similarity=" + Uri.EscapeDataString(reference.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));

        if (query.Count > 0) path += "?" + string.Join("&", query);

        return GetApiAsync(path, ArcanumJsonContext.Default.ApiResponseMemoryExplainDto, cancellationToken);
    }

    public Task<Result<MemorySearchResponse>> SearchMemoryAsync(
        MemorySearchRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request,
            ArcanumJsonContext.Default.MemorySearchRequest);

        return SendRequestAsync(
            HttpMethod.Post,
            "api/memory/search",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseMemorySearchResponse,
            cancellationToken);
    }

    public Task<Result<LexiconListDto>> ListLexiconAsync(
        string? query,
        CancellationToken cancellationToken = default) =>
        GetApiAsync(
            BuildQueryString("api/memory/lexicon", ("q", query)),
            ArcanumJsonContext.Default.ApiResponseLexiconListDto,
            cancellationToken);

    public Task<Result<RetroDownfall.Arcanum.Core.Lexicon.LexiconEntryDto>> GetLexiconAsync(
        string name,
        CancellationToken cancellationToken = default) =>
        GetApiAsync(
            $"api/memory/lexicon/{Uri.EscapeDataString(name)}",
            ArcanumJsonContext.Default.ApiResponseLexiconEntryDto,
            cancellationToken);

    public Task<Result> DeleteLexiconAsync(
        string name,
        CancellationToken cancellationToken = default) =>
        DeleteReturningNoContentAsync(
            $"api/memory/lexicon/{Uri.EscapeDataString(name)}",
            cancellationToken);

    #endregion

    #region Tool Invoke

    public Task<Result<WebSearchWorkflowResult>> SearchWebAsync(
        WebSearchWorkflowRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request,
            ArcanumJsonContext.Default.WebSearchWorkflowRequest);

        return SendRequestAsync(
            HttpMethod.Post,
            "api/web/search",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseWebSearchWorkflowResult,
            cancellationToken);
    }

    public Task<Result<WebBrowseWorkflowResult>> BrowseWebAsync(
        WebBrowseWorkflowRequest request,
        CancellationToken cancellationToken = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            request,
            ArcanumJsonContext.Default.WebBrowseWorkflowRequest);

        return SendRequestAsync(
            HttpMethod.Post,
            "api/web/browse",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseWebBrowseWorkflowResult,
            cancellationToken);
    }

    /// <summary>
    /// Streams the multi-pass research progress as NDJSON. The pass count is unbounded and the host
    /// may be restarted under a long run, so every read failure is mapped to the shared transport
    /// copy and yielded as a terminal error frame — the same contract the ask and chronicle streams
    /// hold. Letting one escape would surface as the generic "unexpected CLI error" instead.
    /// </summary>
    public async IAsyncEnumerable<WebResearchStreamFrame> ResearchWebAsync(
        WebResearchWorkflowRequest body,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        HttpClient client = httpClientFactory.CreateClient(
            StreamingHttpClientName);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            body,
            ArcanumJsonContext.Default.WebResearchWorkflowRequest);

        HttpResponseMessage? response = null;

        ArcanumAuthenticatedHttpResponse? sent = null;

        Error? sendError = null;

        try
        {
            sent = await ArcanumAuthenticatedHttpSender.SendAsync(
                    client,
                    credentialLease,
                    () =>
                    {
                        HttpRequestMessage request = new(
                            HttpMethod.Post,
                            "api/web/research")
                        {
                            Content = new ByteArrayContent(json),
                        };

                        request.Content.Headers.ContentType = JsonUtf8ContentType;

                        return request;
                    },
                    HttpCompletionOption.ResponseHeadersRead,
                    canReplayAfterUnauthorized: true,
                    cancellationToken)
                .ConfigureAwait(false);

            response = sent.Response;
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            sendError = RequestTimeoutError;
        }
        catch (HttpRequestException)
        {
            sendError = RequestUnreachableError;
        }
        catch (IOException)
        {
            sendError = RequestDisconnectedError;
        }

        if (sendError is Error error)
        {
            yield return ResearchError(error);

            yield break;
        }

        if (response is null)
        {
            Error credentialError = sent is { IsAuthenticated: false }
                ? ArcanumApiCredentialFailureMapper.ToError(sent.Credentials)
                : RequestUnreachableError;

            sent?.Dispose();

            yield return ResearchError(credentialError);

            yield break;
        }

        using (sent)
        {
            if (!response.IsSuccessStatusCode)
            {
                (byte[]? responseBytes, string? bodyReadError) = await TryReadStreamErrorBodyAsync(
                        response.Content,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (bodyReadError is not null)
                {
                    yield return ResearchError(
                        new Error(
                            bodyReadError == StreamTimeoutMessage
                                ? ErrorCodes.Connection.Timeout
                                : ErrorCodes.Connection.Unreachable,
                            bodyReadError));

                    yield break;
                }

                ApiResponse<string>? envelope = responseBytes is null
                    ? null
                    : TryDeserialize(
                        responseBytes,
                        ArcanumJsonContext.Default.ApiResponseString);

                yield return ResearchError(
                    envelope is { IsSuccess: false, Error: not null }
                        ? envelope.Error.Value
                        : new Error(
                            "Api.HttpError",
                            $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}"));

                yield break;
            }

            await using Stream stream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);

            using StreamingTextReader streamReader = new(stream, Encoding.UTF8);

            BoundedLineReader reader = new(streamReader, MaxStreamLineLength);

            while (true)
            {
                BoundedLine? read = null;

                string? readError = null;

                try
                {
                    read = await reader.ReadLineAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    readError = TryMapStreamReadFailure(exception, cancellationToken);

                    if (readError is null)
                    {
                        throw;
                    }
                }

                if (readError is not null)
                {
                    yield return ResearchError(
                        new Error(
                            readError == StreamTimeoutMessage
                                ? ErrorCodes.Connection.Timeout
                                : ErrorCodes.Connection.Unreachable,
                            readError));

                    yield break;
                }

                if (read is not { } bounded)
                {
                    break;
                }

                if (bounded.TooLong)
                {
                    yield return ResearchError(
                        new Error(
                            "Api.InvalidResponse",
                            BoundedLineReader.DescribeOversizedLine(MaxStreamLineLength)));

                    continue;
                }

                string line = bounded.Text;

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                WebResearchStreamFrame? frame;

                try
                {
                    frame = JsonSerializer.Deserialize(
                        line,
                        ArcanumJsonContext.Default.WebResearchStreamFrame);
                }
                catch (JsonException)
                {
                    frame = null;
                }

                yield return frame
                    ?? ResearchError(
                        new Error(
                            "Api.InvalidResponse",
                            "Malformed research progress received from the API."));
            }
        }
    }

    private static WebResearchStreamFrame ResearchError(Error error) =>
        new()
        {
            Type = WebResearchStreamFrameType.Error,

            Code = error.Code,

            Message = error.Message,
        };

    /// <summary>
    /// Executes one built-in tool and answers when it finishes. A tool has no Arcanum-owned
    /// duration, so the call uses the unbounded streaming client rather than the headers deadline.
    /// </summary>
    public async Task<Result<ToolInvokeResponse>> InvokeToolAsync(
        string toolName,
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        ToolInvokeRequest request = new(toolName, arguments);

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ArcanumJsonContext.Default.ToolInvokeRequest);

        return await SendRequestAsync(
            HttpMethod.Post,
            "api/tools/invoke",
            json,
            JsonUtf8ContentType,
            ArcanumJsonContext.Default.ApiResponseToolInvokeResponse,
            static (_, _, envelope) => envelope switch
            {
                null => Result<ToolInvokeResponse>.Failure(InvalidResponseError),
                { IsSuccess: false, Error: not null } => Result<ToolInvokeResponse>.Failure(envelope.Error.Value),
                { Data: null } => Result<ToolInvokeResponse>.Failure(InvalidResponseError),
                _ => Result<ToolInvokeResponse>.Success(envelope.Data)
            },
            cancellationToken,
            StreamingHttpClientName).ConfigureAwait(false);
    }

    #endregion
}

public sealed record ChronicleFrame(string Type, DateTimeOffset? Timestamp, string Message);
