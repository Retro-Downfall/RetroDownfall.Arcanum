using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Api.Streaming;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using System.Text.Json;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Tower;

namespace RetroDownfall.Arcanum.Api.Tower;

internal static class InferenceExecuteWriter
{
    /// <summary>
    /// Client-visible NDJSON Error text for caught streaming exceptions (not intentional
    /// provider Error events). Uses the centralized native inference-failure contract.
    /// </summary>
    internal const string PublicStreamFailureMessage =
        PublicInferenceErrorMessages.NativeGenericFailure;

    private static readonly byte[] NewlineBytes = "\n"u8.ToArray();

    private static void PrepareResponse(HttpContext context)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.ContentType = "application/x-ndjson; charset=utf-8";

        CovenantProtectedResponseHeaders.ApplyStreamingDefaultWithoutWeakening(context);

        context.Response.Headers["X-Accel-Buffering"] = "no";
    }

    internal static async ValueTask WritePreflightEventAsync(
        HttpContext context,
        IntelligenceEvent frame,
        CancellationToken cancellationToken)
    {
        PrepareResponse(context);

        await JsonSerializer.SerializeAsync(
            context.Response.Body, frame, ArcanumJsonContext.Default.IntelligenceEvent, cancellationToken)
            .ConfigureAwait(false);

        await context.Response.Body.WriteAsync(NewlineBytes, cancellationToken).ConfigureAwait(false);

        await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// How long a native NDJSON stream may sit idle before a blank keep-alive line goes out: the same
    /// <c>Arcanum:EventBus:HeartbeatSeconds</c> the SSE routes use, <c>0</c> turning it off.
    /// </summary>
    private static TimeSpan ResolveHeartbeatInterval(IServiceProvider? services)
    {
        EventBusSettings eventBus = services
            ?.GetService<IOptionsSnapshot<ArcanumSettings>>()
            ?.Value.ResolveEventBus()
            ?? new EventBusSettings();

        return TimeSpan.FromSeconds(ArcanumSettingClamps.EventBusHeartbeatSeconds(eventBus.HeartbeatSeconds));
    }

    /// <summary>
    /// Yields <paramref name="source"/>'s events, and <see langword="null"/> each time a whole
    /// <paramref name="interval"/> passes with nothing yielded (never when the interval is zero).
    /// </summary>
    /// <remarks>
    /// <para>One <c>MoveNextAsync</c> is outstanding at a time, as an async enumerator requires, and the idle
    /// timer races that same task rather than starting a second. If the consumer stops while one is
    /// outstanding, the source's token is cancelled and the move awaited before the source is disposed,
    /// because an iterator cannot be disposed mid-move.</para>
    /// <para>The idle clock is a timestamp, not a timer per event. A timer is started only when a move is
    /// actually waiting, for whatever is left of the interval since the last thing yielded, and it is kept
    /// across events until it fires; when it fires the clock is read again, so an event that arrived in the
    /// meantime restarts the wait rather than earning a heartbeat. A token stream therefore starts at most one
    /// timer per interval instead of a timer and a linked cancellation source per token.</para>
    /// </remarks>
    /// <param name="delay">The timer; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> unless a test counts it.</param>
    internal static async IAsyncEnumerable<IntelligenceEvent?> WithHeartbeats(
        IAsyncEnumerable<IntelligenceEvent> source,
        TimeSpan interval,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        Func<TimeSpan, CancellationToken, Task> startTimer = delay ?? Task.Delay;

        using CancellationTokenSource sourceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // The timer's own source, cancelled when the stream ends so an outstanding timer does not outlive it.
        using CancellationTokenSource timerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        await using IAsyncEnumerator<IntelligenceEvent> events = source.GetAsyncEnumerator(sourceCts.Token);

        Task<bool>? pendingMove = null;

        Task? timer = null;

        long lastYielded = Stopwatch.GetTimestamp();

        try
        {
            while (true)
            {
                pendingMove ??= events.MoveNextAsync().AsTask();

                if (interval > TimeSpan.Zero && !pendingMove.IsCompleted)
                {
                    TimeSpan idle = Stopwatch.GetElapsedTime(lastYielded);

                    if (idle >= interval)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        lastYielded = Stopwatch.GetTimestamp();

                        yield return null;

                        continue;
                    }

                    timer ??= startTimer(interval - idle, timerCts.Token);

                    if (await Task.WhenAny(pendingMove, timer).ConfigureAwait(false) == timer)
                    {
                        // Fired: read the clock again. An event that arrived since the timer started has
                        // already moved it, and then this is not yet a whole idle interval.
                        timer = null;

                        cancellationToken.ThrowIfCancellationRequested();

                        continue;
                    }
                }

                bool hasNext = await pendingMove.ConfigureAwait(false);

                pendingMove = null;

                if (!hasNext)
                {
                    yield break;
                }

                lastYielded = Stopwatch.GetTimestamp();

                yield return events.Current;
            }
        }
        finally
        {
            await timerCts.CancelAsync().ConfigureAwait(false);

            if (pendingMove is not null)
            {
                await sourceCts.CancelAsync().ConfigureAwait(false);

                try
                {
                    _ = await pendingMove.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The move was abandoned by the consumer; whatever it ended in is not this stream's to report.
                }
            }
        }
    }

    public static async Task WriteStreamAsync(
        HttpContext httpContext,
        IArcanumIntelligenceProvider intelligence,
        PingRequest request,
        CancellationToken cancellationToken,
        InferenceAuditContext? auditContext = null,
        CanonicalCampaignContext? campaign = null,
        TimeSpan? heartbeatInterval = null)
    {
        // Prefer RequestServices in production; tolerate null/partial providers in unit tests.
        IServiceProvider? services = httpContext.RequestServices;

        DisconnectPolicy disconnectPolicy = services
            ?.GetService<IOptionsSnapshot<ArcanumSettings>>()
            ?.Value.ResolveIntelligence().DisconnectPolicy
            ?? DisconnectPolicy.Auto;

        bool continueThenReplay = TurnContextGuards.ResolveContinueThenReplay(httpContext, disconnectPolicy);
        InferenceWorkRegistry.Work? work = httpContext.Features.Get<InferenceWorkRegistry.Work>();

        CancellationToken operatorStop = work?.StopToken ?? CancellationToken.None;

        CancellationToken ownershipLost = TurnIdempotencyAmbient.OwnershipLostToken;
        CancellationToken applicationStopping = services?.GetService<IHostApplicationLifetime>()?.ApplicationStopping
            ?? CancellationToken.None;

        // Keyed work keeps its detached response capture lifetime. An in-progress frame can
        // finish on either surface after Stop cancels inference, so the stopped outcome can follow.
        using CancellationTokenSource transportCts = continueThenReplay
            ? CancellationTokenSource.CreateLinkedTokenSource(applicationStopping, ownershipLost)
            : CancellationTokenSource.CreateLinkedTokenSource(
                httpContext.RequestAborted, cancellationToken, applicationStopping, ownershipLost);

        using CancellationTokenSource streamCts = CancellationTokenSource.CreateLinkedTokenSource(transportCts.Token, operatorStop);

        CancellationToken ct = streamCts.Token;

        CancellationToken transportToken = transportCts.Token;

        PrepareResponse(httpContext);

        ArrayBufferWriter<byte> eventBuffer = new(256);

        Utf8JsonWriter jsonWriter = new(eventBuffer);

        bool responseStarted = httpContext.Response.HasStarted;

        bool clientGone = false;

        string loggerCategory = typeof(InferenceExecuteWriter).FullName ?? nameof(InferenceExecuteWriter);

        ILogger logger = services
            ?.GetService<ILoggerFactory>()
            ?.CreateLogger(loggerCategory)
            ?? NullLoggerFactory.Instance.CreateLogger(loggerCategory);

        try
        {
            ct.ThrowIfCancellationRequested();

            TimeSpan interval = heartbeatInterval ?? ResolveHeartbeatInterval(services);

            IAsyncEnumerable<IntelligenceEvent> frames;

            if (work is null)
            {
                frames = intelligence.StreamPromptAsync(
                    request, ArcanumInvocationContexts.ForTurn(httpContext, request, campaign), ct, auditContext);
            }
            else if (work.SupportsMessages && !request.ForwardClientTools && !InferenceContextBuilder.HasStatelessMessages(request)
                && services?.GetService<ISessionInputStore>() is { } inputs
                && services.GetService<InferenceWorkMessagePreparation>() is { } messagePreparation)
            {
                frames = InferenceWorkStream.RunAsync(
                    httpContext, work, intelligence, request, campaign, auditContext, inputs, messagePreparation, ct);
            }
            else
            {
                frames = InferenceWorkStream.RunUnsteeredAsync(httpContext, work, intelligence, request, campaign, auditContext, ct);
            }

            await foreach (IntelligenceEvent? tick in WithHeartbeats(frames, interval, ct).ConfigureAwait(false))
            {
                // Claim before the source can resume. A failed flush or replay-only drain must
                // not let the public iterator's ordinary-consumer continuation acknowledge it.
                Action? acknowledgeDelivery = tick?.DeliveryAcknowledgement?.Claim();

                if (tick is { } frame && work is not null)
                {
                    if (frame.Type is IntelligenceEventType.Result or IntelligenceEventType.Error)
                    {
                        work.SealOutcome(frame.Type == IntelligenceEventType.Result ? "completed" : "failed");
                    }

                    if (frame.Type == IntelligenceEventType.SessionBound && Guid.TryParse(frame.Data, out Guid sessionId))
                    {
                        work.BindSession(sessionId);
                    }

                    operatorStop.ThrowIfCancellationRequested();
                }

                if (clientGone)
                {
                    // Continue-then-replay: drain remaining events without writing.
                    continue;
                }

                if (tick is null)
                {
                    // The provider has said nothing for a whole interval. A blank line is the NDJSON
                    // keep-alive: every reader skips it, and it is written here, between frames, never
                    // inside one, so it can never split a document.
                    try
                    {
                        await httpContext.Response.Body.WriteAsync(NewlineBytes, transportToken).ConfigureAwait(false);

                        await httpContext.Response.Body.FlushAsync(transportToken).ConfigureAwait(false);

                        responseStarted = true;
                    }
                    catch (Exception heartbeatEx) when (ClientDisconnect.IsClientDisconnect(heartbeatEx, httpContext))
                    {
                        clientGone = true;

                        if (!continueThenReplay)
                        {
                            streamCts.Cancel();
                            break;
                        }
                    }

                    continue;
                }

                IntelligenceEvent ev = tick;

                if (ev.Type == IntelligenceEventType.Error)
                {
                    // A provider that yields IntelligenceEventType.Error as an
                    // ordinary element of its own event stream — not by throwing — completes this
                    // await foreach normally, same as a genuine success. Status stays 200 (headers
                    // already sent) and the body is non-empty, so without this, PersistClaimAsync's
                    // own buffered/aborted fallback would cache the failure as a permanently
                    // replayable "success." Set eagerly, the moment the Error event is seen, rather
                    // than deferred to after the loop: if the client disconnects or the enumerator
                    // faults on a later MoveNextAsync, the decision is already made before whichever
                    // exit path runs.
                    TurnContextGuards.MarkIdempotencyNeverCache(httpContext);
                }

                eventBuffer.ResetWrittenCount();

                jsonWriter.Reset();

                JsonSerializer.Serialize(jsonWriter, ev, ArcanumJsonContext.Default.IntelligenceEvent);

                eventBuffer.Write(NewlineBytes);

                try
                {
                    await httpContext.Response.Body.WriteAsync(eventBuffer.WrittenMemory, transportToken).ConfigureAwait(false);

                    await httpContext.Response.Body.FlushAsync(transportToken).ConfigureAwait(false);

                    responseStarted = true;

                    acknowledgeDelivery?.Invoke();
                }
                catch (Exception writeEx) when (ClientDisconnect.IsClientDisconnect(writeEx, httpContext))
                {
                    clientGone = true;

                    if (!continueThenReplay)
                    {
                        streamCts.Cancel();
                        break;
                    }
                }
            }

            work?.SealOutcome("interrupted");

            operatorStop.ThrowIfCancellationRequested();

            applicationStopping.ThrowIfCancellationRequested();

            if (!clientGone || continueThenReplay)
            {
                TurnContextGuards.MarkIdempotencyTerminal(httpContext);
            }
        }
        catch (OperationCanceledException failure)
        {
            if (operatorStop.IsCancellationRequested)
            {
                if (!transportToken.IsCancellationRequested)
                {
                    await InferenceWorkEndpoints.WriteStoppedAsync(httpContext).ConfigureAwait(false);
                }

                return;
            }

            if (applicationStopping.IsCancellationRequested)
            {
                // A partial body is not a replayable response merely because the client is still connected.
                TurnContextGuards.MarkIdempotencyNeverCache(httpContext);

                return;
            }

            if (ownershipLost.IsCancellationRequested)
            {
                return;
            }

            if (httpContext.RequestAborted.IsCancellationRequested && !continueThenReplay)
            {
                return;
            }

            if (continueThenReplay && httpContext.RequestAborted.IsCancellationRequested)
            {
                // Inference CTS was not linked to RequestAborted; treat as clean finish if producer ended.
                return;
            }

            work?.SealOutcome("failed");

            if (operatorStop.IsCancellationRequested)
            {
                if (!transportToken.IsCancellationRequested) await InferenceWorkEndpoints.WriteStoppedAsync(httpContext).ConfigureAwait(false);

                return;
            }

            logger.LogError(
                "Stream inference failed with exception type {ExceptionType} (responseStarted={ResponseStarted}, trace={TraceId}).",
                failure.GetType().FullName,
                responseStarted,
                httpContext.TraceIdentifier);

            // Not calling MarkIdempotencyTerminal here is not by itself
            // enough — PersistClaimAsync's own buffered/aborted fallback treats any non-empty,
            // non-aborted body as terminal independent of the marker, and a client that is still
            // connected here (httpContext.RequestAborted is false in every branch that reaches this
            // point; the three early returns above cover the cases where it is true) leaves that
            // fallback free to cache this failure frame anyway. Set explicitly and unconditionally,
            // before the write attempt, so it holds even if the write itself then fails.
            TurnContextGuards.MarkIdempotencyNeverCache(httpContext);

            try
            {
                IntelligenceEvent cancelEvent = new(
                    IntelligenceEventType.Error,
                    PublicStreamFailureMessage,
                    ErrorCodes.Hub.Error);

                eventBuffer.ResetWrittenCount();
                jsonWriter.Reset();
                JsonSerializer.Serialize(jsonWriter, cancelEvent, ArcanumJsonContext.Default.IntelligenceEvent);
                eventBuffer.Write(NewlineBytes);
                await httpContext.Response.Body.WriteAsync(eventBuffer.WrittenMemory, CancellationToken.None)
                    .ConfigureAwait(false);
                await httpContext.Response.Body.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception writeEx) when (ClientDisconnect.IsClientDisconnect(writeEx, httpContext))
            {
            }
        }
        // Direction matters here. The write-side catches above already absorb a broken pipe on the
        // response socket; anything reaching this whole-pipeline catch came out of the producer's
        // MoveNextAsync. An IOException/HttpIOException raised there while the client socket is
        // still healthy is a PROVIDER fault, and the caller is owed the terminal Error frame the
        // general catch below writes — so only classify it as a disconnect when the client really
        // is gone.
        catch (Exception ex) when (
            ClientDisconnect.IsClientDisconnect(ex, httpContext)
            && (clientGone || httpContext.RequestAborted.IsCancellationRequested))
        {
            if (!continueThenReplay)
            {
                streamCts.Cancel();
            }
        }
        catch (Exception ex)
        {
            work?.SealOutcome("failed");

            if (operatorStop.IsCancellationRequested)
            {
                if (!transportToken.IsCancellationRequested) await InferenceWorkEndpoints.WriteStoppedAsync(httpContext).ConfigureAwait(false);

                return;
            }

            logger.LogError(
                "Stream inference failed with exception type {ExceptionType} (responseStarted={ResponseStarted}, trace={TraceId}).",
                ex.GetType().FullName,
                responseStarted,
                httpContext.TraceIdentifier);

            IntelligenceEvent errorEvent = new(
                IntelligenceEventType.Error,
                PublicStreamFailureMessage,
                ErrorCodes.Hub.Error);

            // See the matching comment in the OperationCanceledException arm
            // above — a client still connected here (the common case for a provider-side fault)
            // left PersistClaimAsync's own buffered/aborted fallback free to cache this failure
            // frame regardless of whether the terminal marker was set, so this has to say so
            // explicitly.
            TurnContextGuards.MarkIdempotencyNeverCache(httpContext);

            eventBuffer.ResetWrittenCount();

            jsonWriter.Reset();

            JsonSerializer.Serialize(jsonWriter, errorEvent, ArcanumJsonContext.Default.IntelligenceEvent);

            eventBuffer.Write(NewlineBytes);

            try
            {
                await httpContext.Response.Body.WriteAsync(eventBuffer.WrittenMemory, httpContext.RequestAborted).ConfigureAwait(false);

                await httpContext.Response.Body.FlushAsync(httpContext.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception writeEx) when (ClientDisconnect.IsClientDisconnect(writeEx, httpContext))
            {
            }
            catch (Exception writeEx)
            {
                logger.LogWarning(
                    "Failed to write stream error frame after inference failure; exception type {ExceptionType}, trace {TraceId}.",
                    writeEx.GetType().FullName,
                    httpContext.TraceIdentifier);
            }
        }
        finally
        {
            jsonWriter.Dispose();
        }
    }
}
