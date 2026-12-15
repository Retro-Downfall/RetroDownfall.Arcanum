using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;
using System.Text.Json;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Api.Intelligence.TurnEngine;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Api.Tower;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Tests.Fixtures;
using Serilog.Core;
using Serilog.Events;

namespace RetroDownfall.Arcanum.Tests.Api.Tower;

[Collection("ProcessGlobalSeam")]
public sealed class InferenceExecuteWriterTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("disconnect")]
    [InlineData("replay")]
    [InlineData("cancel")]
    public async Task Delivery_acknowledgement_requires_successful_flush_including_replay_drain(string outcome)
    {
        DeliverySource source = new();

        DeliveryIntelligenceProvider intelligence = new(source);

        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(30));

        await using DeliveryFlushStream body = new(outcome is "disconnect" or "replay");

        DefaultHttpContext context = new();

        context.Response.Body = body;

        context.RequestAborted = cancellation.Token;

        if (outcome == "replay")
        {
            context.Request.Headers.Append("Idempotency-Key", "receipt-replay");
        }

        Task writing = InferenceExecuteWriter.WriteStreamAsync(context, intelligence, new("prompt"), cancellation.Token,
            heartbeatInterval: TimeSpan.Zero);

        try
        {
            await body.Entered.Task.WaitAsync(cancellation.Token);

            Assert.Equal(0, source.Acknowledgements);

            if (outcome == "cancel")
            {
                await cancellation.CancelAsync();
            }

            body.Release.TrySetResult();

            await writing;

            Assert.Equal(outcome == "success" ? 2 : 0, source.Acknowledgements);

            string wire = Encoding.UTF8.GetString(body.ToArray());

            Assert.DoesNotContain("acknowledgement", wire, StringComparison.OrdinalIgnoreCase);

            Assert.DoesNotContain("callback", wire, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            body.Release.TrySetResult();

            await cancellation.CancelAsync();

            await writing;
        }
    }

    [Theory]
    [InlineData("advance")]
    [InlineData("abandon")]
    [InlineData("cancel")]
    public async Task Delivery_acknowledgement_for_plain_consumers_requires_advancing_after_receipt(string outcome)
    {
        DeliverySource source = new();

        DeliveryIntelligenceProvider intelligence = new(source);

        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(30));

        await using IAsyncEnumerator<IntelligenceEvent> reader = intelligence.StreamPromptAsync(
            new("prompt"), ArcanumInvocationContext.None, cancellation.Token).GetAsyncEnumerator(cancellation.Token);

        Assert.True(await reader.MoveNextAsync());

        Assert.Equal(0, source.Acknowledgements);

        if (outcome == "advance")
        {
            Assert.True(await reader.MoveNextAsync());

            Assert.Equal(1, source.Acknowledgements);
        }
        else if (outcome == "cancel")
        {
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());
        }

        await reader.DisposeAsync();

        Assert.Equal(outcome == "advance" ? 1 : 0, source.Acknowledgements);
    }

    private sealed class DeliverySource : ITurnEventSource
    {
        internal int Acknowledgements;

        public async IAsyncEnumerable<TurnEvent> RunTurnAsync(TurnExecutionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken executionToken)
        {
            for (int index = 0; index < 2; index++)
            {
                executionToken.ThrowIfCancellationRequested();

                yield return new TurnStatusChanged(new(Guid.NewGuid(), index, DateTimeOffset.UtcNow), "progress")
                {
                    DeliveryAcknowledgement = new(() => Interlocked.Increment(ref Acknowledgements)),
                };
            }

            await Task.CompletedTask;
        }
    }

    private sealed class DeliveryIntelligenceProvider(DeliverySource source) : IArcanumIntelligenceProvider
    {
        public Task<Result<PromptTurnResult>> ExecutePromptAsync(PingRequest request, ArcanumInvocationContext invocationContext,
            CancellationToken cancellationToken, InferenceAuditContext? auditContext = null) => throw new NotSupportedException();

        public IAsyncEnumerable<IntelligenceEvent> StreamPromptAsync(PingRequest request, ArcanumInvocationContext invocationContext,
            CancellationToken cancellationToken, InferenceAuditContext? auditContext = null) =>
            new TurnExecutionCoordinator(source).ExecuteIntelligenceStreamAsync(request, invocationContext, cancellationToken, auditContext);
    }

    private sealed class DeliveryFlushStream(bool fail) : MemoryStream
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            Entered.TrySetResult();

            await Release.Task.WaitAsync(cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            if (fail)
            {
                throw new IOException("response flush disconnected");
            }

            await base.FlushAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task WriteStreamAsync_StreamExceptionDuringErrorFrameWrite_DoesNotPropagate()
    {
        ServiceCollection services = new();

        services.AddLogging();

        ServiceProvider provider = services.BuildServiceProvider();

        ThrowingStream body = new();

        DefaultHttpContext httpContext = new();

        httpContext.RequestServices = provider;

        httpContext.Response.Body = body;

        CancellationTokenSource cts = new();

        httpContext.RequestAborted = cts.Token;

        FakeIntelligenceProvider intelligence = new();

        intelligence.NextStreamException = new InvalidOperationException("stream boom");

        body.ThrowOnNextWrite = true;

        PingRequest request = new(Prompt: string.Empty, WorkingDirectory: string.Empty);

        await InferenceExecuteWriter.WriteStreamAsync(httpContext, intelligence, request, cts.Token);

        Assert.True(body.WritesAttempted > 0);
    }

    /// <summary>
    /// A token stream does not pay for a heartbeat timer per token: the idle clock is one timer that is
    /// replaced only when it fires, not one started (and cancelled) for every provider event.
    /// </summary>
    [Fact]
    public async Task A_busy_stream_starts_no_heartbeat_timer_per_event()
    {
        const int events = 500;

        int timersStarted = 0;

        Task CountingDelay(TimeSpan interval, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref timersStarted);

            return Task.Delay(interval, cancellationToken);
        }

        int yielded = 0;

        await foreach (IntelligenceEvent? tick in InferenceExecuteWriter.WithHeartbeats(
            ManyTokensAsync(events),
            TimeSpan.FromHours(1),
            CancellationToken.None,
            CountingDelay))
        {
            Assert.NotNull(tick);

            yielded++;
        }

        Assert.Equal(events, yielded);

        Assert.True(timersStarted <= 1, $"{timersStarted} heartbeat timers were started for {events} events.");
    }

    /// <summary>
    /// The idle clock restarts at each event: a heartbeat follows a whole interval with nothing sent, and
    /// is not owed just because the interval elapsed since an earlier one.
    /// </summary>
    [Fact]
    public async Task A_heartbeat_follows_a_whole_idle_interval_after_the_last_event()
    {
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<IntelligenceEvent> OneThenWaitAsync()
        {
            yield return new IntelligenceEvent(IntelligenceEventType.Token, "first");

            await release.Task;

            yield return new IntelligenceEvent(IntelligenceEventType.Token, "second");
        }

        List<string> seen = [];

        await foreach (IntelligenceEvent? tick in InferenceExecuteWriter.WithHeartbeats(
            OneThenWaitAsync(),
            TimeSpan.FromMilliseconds(50),
            CancellationToken.None))
        {
            seen.Add(tick?.Message ?? "heartbeat");

            if (tick is null)
            {
                release.TrySetResult();
            }
        }

        Assert.Equal("first", seen[0]);

        Assert.Equal("heartbeat", seen[1]);

        Assert.Equal("second", seen[^1]);
    }

    private static async IAsyncEnumerable<IntelligenceEvent> ManyTokensAsync(int count)
    {
        for (int index = 0; index < count; index++)
        {
            yield return new IntelligenceEvent(IntelligenceEventType.Token, index.ToString(System.Globalization.CultureInfo.InvariantCulture));

            if (index % 50 == 0)
            {
                await Task.Yield();
            }
        }
    }

    /// <summary>
    /// A stream that is waiting on the provider is not silent: a blank NDJSON line goes out on a timer, so an
    /// idle connection survives the proxies and clients that drop one that says nothing.
    /// </summary>
    /// <remarks>
    /// A blank line is the NDJSON keep-alive: the format is one JSON document per non-blank line, so every
    /// reader skips it. It is written between frames only, never inside one.
    /// </remarks>
    [Fact]
    public async Task Idle_stream_emits_heartbeat_newline_within_interval()
    {
        ServiceCollection services = new();

        services.AddLogging();

        ServiceProvider provider = services.BuildServiceProvider();

        MemoryStream body = new();

        DefaultHttpContext httpContext = new();

        httpContext.RequestServices = provider;

        httpContext.Response.Body = body;

        using CancellationTokenSource cts = new();

        httpContext.RequestAborted = cts.Token;

        FakeIntelligenceProvider intelligence = new()
        {
            NextText = "after-the-wait",
            StreamGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };

        PingRequest request = new(Prompt: string.Empty, WorkingDirectory: string.Empty);

        Task writing = InferenceExecuteWriter.WriteStreamAsync(
            httpContext,
            intelligence,
            request,
            cts.Token,
            heartbeatInterval: TimeSpan.FromMilliseconds(50));

        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(10);

        while (body.Length < 2 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        // Still waiting on the provider: nothing but heartbeats has been written.
        string idleOutput = Encoding.UTF8.GetString(body.ToArray());

        Assert.False(writing.IsCompleted);

        Assert.True(idleOutput.Length >= 2, "No heartbeat was written while the stream sat idle.");

        Assert.All(idleOutput, static character => Assert.Equal('\n', character));

        intelligence.StreamGate.SetResult();

        await writing;

        string output = Encoding.UTF8.GetString(body.ToArray());

        string[] documents = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.NotEmpty(documents);

        Assert.Contains(documents, static line => line.Contains("after-the-wait", StringComparison.Ordinal));

        // Every non-blank line is a whole JSON document, so a heartbeat never lands inside a frame.
        Assert.All(documents, static line => JsonDocument.Parse(line).Dispose());
    }

    [Fact]
    public async Task WriteStreamAsync_RequestAborted_ReturnsCleanlyWithoutErrorFrame()
    {
        ServiceCollection services = new();

        RecordingLoggerProvider recording = new();
        services.AddLogging(builder => builder.AddProvider(recording));

        ServiceProvider provider = services.BuildServiceProvider();

        MemoryStream body = new();

        DefaultHttpContext httpContext = new();

        httpContext.RequestServices = provider;

        httpContext.Response.Body = body;

        CancellationTokenSource requestAborted = new();

        httpContext.RequestAborted = requestAborted.Token;

        FakeIntelligenceProvider intelligence = new();

        intelligence.NextStreamException = new OperationCanceledException(requestAborted.Token);

        requestAborted.Cancel();

        PingRequest request = new(Prompt: string.Empty, WorkingDirectory: string.Empty);

        await InferenceExecuteWriter.WriteStreamAsync(httpContext, intelligence, request, CancellationToken.None);

        string output = System.Text.Encoding.UTF8.GetString(body.ToArray());

        Assert.DoesNotContain("error", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(InferenceExecuteWriter.PublicStreamFailureMessage, output, StringComparison.Ordinal);
        Assert.DoesNotContain(recording.Entries, static entry => entry.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task WriteStreamAsync_ContinueThenReplay_IgnoresRequestAbortAndFinishesTerminally()
    {
        ServiceCollection services = new();
        services.AddLogging();

        ServiceProvider provider = services.BuildServiceProvider();
        MemoryStream body = new();
        DefaultHttpContext httpContext = new();
        httpContext.RequestServices = provider;
        httpContext.Response.Body = body;
        httpContext.Request.Headers.Append("Idempotency-Key", "continue-after-disconnect");

        using CancellationTokenSource requestAborted = new();
        httpContext.RequestAborted = requestAborted.Token;
        requestAborted.Cancel();

        FakeIntelligenceProvider intelligence = new()
        {
            NextText = "completed-after-disconnect",
        };

        PingRequest request = new(Prompt: string.Empty, WorkingDirectory: string.Empty);

        await InferenceExecuteWriter.WriteStreamAsync(
            httpContext,
            intelligence,
            request,
            requestAborted.Token);

        string output = System.Text.Encoding.UTF8.GetString(body.ToArray());

        Assert.Contains("completed-after-disconnect", output, StringComparison.Ordinal);
        Assert.True(TurnContextGuards.IsIdempotencyTerminal(httpContext));
        Assert.False(intelligence.StreamCancellationObserved);
    }

    [Fact]
    public async Task WriteStreamAsync_OwnershipLoss_CancelsContinueThenReplayWithoutTerminalSuccess()
    {
        ServiceCollection services = new();
        RecordingLoggerProvider logs = new();
        services.AddLogging(builder => builder.AddProvider(logs));

        ServiceProvider provider = services.BuildServiceProvider();
        MemoryStream body = new();
        DefaultHttpContext httpContext = new();
        httpContext.RequestServices = provider;
        httpContext.Response.Body = body;
        httpContext.Request.Headers.Append("Idempotency-Key", "ownership-loss");

        using CancellationTokenSource ownershipLost = new();
        BlockingStreamIntelligenceProvider intelligence = new();

        try
        {
            TurnIdempotencyAmbient.Publish(ownershipLost.Token);

            Task write = InferenceExecuteWriter.WriteStreamAsync(
                httpContext,
                intelligence,
                new PingRequest(Prompt: string.Empty, WorkingDirectory: string.Empty),
                CancellationToken.None);

            await intelligence.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ownershipLost.Cancel();
            await write.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            TurnIdempotencyAmbient.Clear();
        }

        Assert.True(intelligence.CancellationObserved);
        Assert.False(TurnContextGuards.IsIdempotencyTerminal(httpContext));
        Assert.DoesNotContain(logs.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteStreamAsync_HostStopping_CancelsInferenceWithoutCachingPartialOutput(bool keyed)
    {
        using CancellationTokenSource stopping = new();

        using CancellationTokenSource cleanup = new();

        RecordingLoggerProvider logs = new();

        using ServiceProvider services = new ServiceCollection()
            .AddLogging(builder => builder.AddProvider(logs))
            .AddSingleton<IHostApplicationLifetime>(new StoppingLifetime(stopping.Token))
            .BuildServiceProvider();

        using MemoryStream body = new();

        DefaultHttpContext context = new() { RequestServices = services };

        context.Response.Body = body;

        if (keyed)
        {
            context.Request.Headers.Append("Idempotency-Key", "host-shutdown");
        }

        BlockingStreamIntelligenceProvider intelligence = new(emitPartialOutput: true);

        TurnIdempotencyAmbient.Publish(cleanup.Token);

        Task write = InferenceExecuteWriter.WriteStreamAsync(
            context, intelligence, new PingRequest("prompt"), CancellationToken.None);

        try
        {
            await intelligence.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await stopping.CancelAsync();

            Assert.Same(write, await Task.WhenAny(write, Task.Delay(TimeSpan.FromSeconds(2))));

            await write;

            Assert.True(intelligence.CancellationObserved);

            string output = Encoding.UTF8.GetString(body.ToArray());

            Assert.Contains("partial-output", output, StringComparison.Ordinal);

            Assert.DoesNotContain(InferenceExecuteWriter.PublicStreamFailureMessage, output, StringComparison.Ordinal);

            Assert.False(TurnContextGuards.IsIdempotencyTerminal(context));

            Assert.True(TurnContextGuards.IsIdempotencyNeverCache(context));

            Assert.DoesNotContain(logs.Entries, entry => entry.Level == LogLevel.Error);
        }
        finally
        {
            await cleanup.CancelAsync();

            await write.WaitAsync(TimeSpan.FromSeconds(5));

            TurnIdempotencyAmbient.Clear();
        }
    }

    [Fact]
    public async Task WriteStreamAsync_UnexpectedCancellation_WritesSanitizedFailure()
    {
        ServiceCollection services = new();

        services.AddLogging();

        ServiceProvider provider = services.BuildServiceProvider();

        MemoryStream body = new();

        DefaultHttpContext httpContext = new();

        httpContext.RequestServices = provider;

        httpContext.Response.Body = body;

        CancellationTokenSource requestAborted = new();

        httpContext.RequestAborted = requestAborted.Token;

        FakeIntelligenceProvider intelligence = new();

        // Neither RequestAborted nor the caller token is cancelled. There is no host-owned
        // inference deadline, so an unexpected provider cancellation is a generic failure.
        intelligence.NextStreamException = new OperationCanceledException();

        PingRequest request = new(Prompt: string.Empty, WorkingDirectory: string.Empty);

        await InferenceExecuteWriter.WriteStreamAsync(httpContext, intelligence, request, CancellationToken.None);

        string output = System.Text.Encoding.UTF8.GetString(body.ToArray());

        Assert.Contains(InferenceExecuteWriter.PublicStreamFailureMessage, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteStreamAsync_ProviderSideIoExceptionWithHealthyClient_WritesSanitizedFailure()
    {
        ServiceCollection services = new();

        services.AddLogging();

        ServiceProvider provider = services.BuildServiceProvider();

        MemoryStream body = new();

        DefaultHttpContext httpContext = new();

        httpContext.RequestServices = provider;

        httpContext.Response.Body = body;

        CancellationTokenSource requestAborted = new();

        httpContext.RequestAborted = requestAborted.Token;

        FakeIntelligenceProvider intelligence = new();

        // The producer socket broke, not the client one: RequestAborted is never cancelled, so
        // this is a provider fault and the caller is owed a terminal Error frame.
        intelligence.NextStreamException = new IOException("provider stream failed");

        PingRequest request = new(Prompt: string.Empty, WorkingDirectory: string.Empty);

        await InferenceExecuteWriter.WriteStreamAsync(httpContext, intelligence, request, CancellationToken.None);

        string output = System.Text.Encoding.UTF8.GetString(body.ToArray());

        Assert.Contains(InferenceExecuteWriter.PublicStreamFailureMessage, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteStreamAsync_ClientDisconnectDuringWrite_SuppressesErrorFrame()
    {
        ServiceCollection services = new();

        services.AddLogging();

        ServiceProvider provider = services.BuildServiceProvider();

        ThrowingStream body = new();

        DefaultHttpContext httpContext = new();

        httpContext.RequestServices = provider;

        httpContext.Response.Body = body;

        CancellationTokenSource requestAborted = new();

        httpContext.RequestAborted = requestAborted.Token;

        FakeIntelligenceProvider intelligence = new()
        {
            NextText = "partial",
        };

        body.ThrowOnNextWrite = true;

        PingRequest request = new(Prompt: string.Empty, WorkingDirectory: string.Empty);

        await InferenceExecuteWriter.WriteStreamAsync(httpContext, intelligence, request, CancellationToken.None);

        Assert.DoesNotContain(
            body.CapturedWrittenText,
            written => written.Contains(InferenceExecuteWriter.PublicStreamFailureMessage, StringComparison.Ordinal));
    }

    [Fact]
    public async Task WriteStreamAsync_HostCallerCancellation_WritesSanitizedFailure()
    {
        ServiceCollection services = new();

        services.AddLogging();

        ServiceProvider provider = services.BuildServiceProvider();

        MemoryStream body = new();

        DefaultHttpContext httpContext = new();

        httpContext.RequestServices = provider;

        httpContext.Response.Body = body;

        CancellationTokenSource requestAborted = new();

        httpContext.RequestAborted = requestAborted.Token;

        CancellationTokenSource hostCancel = new();

        FakeIntelligenceProvider intelligence = new();

        intelligence.NextStreamException = new OperationCanceledException(hostCancel.Token);

        hostCancel.Cancel();

        PingRequest request = new(Prompt: string.Empty, WorkingDirectory: string.Empty);

        await InferenceExecuteWriter.WriteStreamAsync(httpContext, intelligence, request, hostCancel.Token);

        string output = System.Text.Encoding.UTF8.GetString(body.ToArray());

        Assert.Contains(InferenceExecuteWriter.PublicStreamFailureMessage, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("canceled")]
    [InlineData("task-canceled")]
    public async Task WriteStreamAsync_UnexpectedFailure_WritesSanitizedErrorFrameAndLogsSafeMetadata(string failureKind)
    {
        const string canary = "CANARY_PROVIDER_CREDENTIAL_RESPONSE_BODY";
        ServiceCollection services = new();

        RecordingLoggerProvider recording = new();
        RecordingSerilogSink globalRecording = new();
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddProvider(recording);
            builder.SetMinimumLevel(LogLevel.Trace);
        });

        ServiceProvider provider = services.BuildServiceProvider();

        MemoryStream body = new();

        DefaultHttpContext httpContext = new();

        httpContext.RequestServices = provider;

        httpContext.Response.Body = body;

        CancellationTokenSource cts = new();

        httpContext.RequestAborted = cts.Token;

        FakeIntelligenceProvider intelligence = new();

        Exception failure = failureKind switch
        {
            "canceled" => new OperationCanceledException(canary),
            "task-canceled" => new TaskCanceledException(canary),
            _ => new InvalidOperationException(canary),
        };
        intelligence.NextStreamException = failure;
        httpContext.TraceIdentifier = "stream-failure-trace";

        PingRequest request = new(Prompt: string.Empty, WorkingDirectory: string.Empty);
        Serilog.ILogger previousLogger = Serilog.Log.Logger;
        using Logger testLogger = new Serilog.LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(globalRecording)
            .CreateLogger();
        Serilog.Log.Logger = testLogger;

        try
        {
            await InferenceExecuteWriter.WriteStreamAsync(httpContext, intelligence, request, cts.Token);
        }
        finally
        {
            Serilog.Log.Logger = previousLogger;
        }

        string output = System.Text.Encoding.UTF8.GetString(body.ToArray());
        List<IntelligenceEvent> frames = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(static line => JsonSerializer.Deserialize(
                line,
                ArcanumJsonContext.Default.IntelligenceEvent))
            .OfType<IntelligenceEvent>()
            .ToList();

        IntelligenceEvent error = Assert.Single(
            frames,
            static frame => frame.Type == IntelligenceEventType.Error);
        Assert.Equal(InferenceExecuteWriter.PublicStreamFailureMessage, error.Message);
        Assert.DoesNotContain(canary, output, StringComparison.Ordinal);

        List<string> allFailureLogs =
        [
            .. recording.Entries
                .Where(static entry => entry.Level >= LogLevel.Error)
                .Select(static entry => entry.Message + entry.Exception),
            .. globalRecording.Events
                .Where(static entry => entry.Level >= LogEventLevel.Error)
                .Select(static entry => entry.RenderMessage() + entry.Exception),
        ];
        string failureLog = Assert.Single(allFailureLogs);
        Assert.Contains(failure.GetType().FullName!, failureLog, StringComparison.Ordinal);
        Assert.Contains("responseStarted=", failureLog, StringComparison.Ordinal);
        Assert.Contains("stream-failure-trace", failureLog, StringComparison.Ordinal);
        Assert.All(recording.Entries, static entry => Assert.Null(entry.Exception));
        Assert.All(globalRecording.Events, static entry => Assert.Null(entry.Exception));
        Assert.DoesNotContain(canary, failureLog, StringComparison.Ordinal);
    }

    // W3.4 Group A (S10): a client disconnect mid-stream must (a) cancel the linked inference
    // CTS so the producer stops promptly, (b) not write an error event to a dead socket,
    // and (c) not propagate an unhandled exception. The ThrowingStream raises IOException
    // (broken pipe) on the first token write. With the fix, the disconnect catch cancels
    // streamCts (observed via the fake's cancellation registration) and breaks silently —
    // no error frame is written and the call returns normally.
    [Fact]
    public async Task WriteStreamAsync_ClientDisconnectMidStream_CancelsInferenceAndDoesNotWriteErrorFrame()
    {
        ServiceCollection services = new();

        services.AddLogging();

        ServiceProvider provider = services.BuildServiceProvider();

        ThrowingStream body = new();

        DefaultHttpContext httpContext = new();

        httpContext.RequestServices = provider;

        httpContext.Response.Body = body;

        CancellationTokenSource cts = new();

        httpContext.RequestAborted = cts.Token;

        FakeIntelligenceProvider intelligence = new();

        body.ThrowOnNextWrite = true;

        PingRequest request = new(Prompt: string.Empty, WorkingDirectory: string.Empty);

        await InferenceExecuteWriter.WriteStreamAsync(httpContext, intelligence, request, cts.Token);

        Assert.True(intelligence.StreamCancellationObserved, "Inference CTS was not cancelled after client disconnect.");

        Assert.True(body.WritesAttempted > 0);

        Assert.Empty(body.CapturedWrittenText);
    }

    // Mid-stream exceptions must still emit a terminal Error frame when the client is writable
    // (native NDJSON wire contract), even after partial output has been streamed.
    [Fact]
    public async Task WriteStreamAsync_LateStreamExceptionAfterStart_WritesTerminalErrorFrame()
    {
        ServiceCollection services = new();

        services.AddLogging();

        ServiceProvider provider = services.BuildServiceProvider();

        MemoryStream body = new();

        DefaultHttpContext httpContext = new();

        httpContext.RequestServices = provider;

        httpContext.Response.Body = body;

        CancellationTokenSource cts = new();

        httpContext.RequestAborted = cts.Token;

        FakeIntelligenceProvider intelligence = new();

        intelligence.ThrowOnSecondYield = new InvalidOperationException("late boom");

        PingRequest request = new(Prompt: string.Empty, WorkingDirectory: string.Empty);

        await InferenceExecuteWriter.WriteStreamAsync(httpContext, intelligence, request, cts.Token);

        string output = System.Text.Encoding.UTF8.GetString(body.ToArray());

        Assert.Contains("error", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("late boom", output, StringComparison.Ordinal);
        Assert.Contains(InferenceExecuteWriter.PublicStreamFailureMessage, output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Operator_stop_cancels_inference_without_aborting_a_held_response_write(bool heartbeat, bool keyed)
    {
        InferenceWorkRegistry registry = new(TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<InferenceWorkRegistry>.Instance);

        PingRequest request = new("prompt");

        InferenceWorkRegistry.Work work = registry.Begin(request);

        work.MarkRunning(request);

        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();

        DefaultHttpContext context = new() { RequestServices = services };

        StartedResponseFeature response = new();

        context.Features.Set<IHttpResponseFeature>(response);

        context.Features.Set(work);

        await using HeldResponseWrite body = new();

        context.Response.Body = body;

        if (keyed)
        {
            context.Request.Headers.Append("Idempotency-Key", "held-response-write");
        }

        CancelObservedInference inference = new(heartbeat);

        Task writing = InferenceExecuteWriter.WriteStreamAsync(context, inference, request, CancellationToken.None,
            heartbeatInterval: heartbeat ? TimeSpan.FromMilliseconds(10) : TimeSpan.Zero);

        try
        {
            CancellationToken firstWrite = await body.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(5));

            response.Started = true;

            Assert.Equal("stopRequested", registry.Stop(work.Id)?.State);

            if (work.StopCallbacks is { } callbacks)
            {
                await callbacks.WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.False(firstWrite.IsCancellationRequested);

            await inference.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(writing.IsCompleted);

            body.Release.TrySetResult();

            await writing.WaitAsync(TimeSpan.FromSeconds(5));

            string output = Encoding.UTF8.GetString(body.ToArray());

            Assert.Contains("Hub.InferenceStopped", output, StringComparison.Ordinal);

            Assert.Equal(1, inference.Calls);
        }
        finally
        {
            body.Release.TrySetResult();

            registry.Stop(work.Id);

            await writing.WaitAsync(TimeSpan.FromSeconds(5));

            await work.SettleAsync();
        }
    }

    [Fact]
    public async Task Keyed_request_abort_preserves_an_in_progress_response_capture()
    {
        using CancellationTokenSource disconnected = new();

        DefaultHttpContext context = new() { RequestAborted = disconnected.Token };

        context.Request.Headers.Append("Idempotency-Key", "held-write-client-disconnect");

        await using HeldResponseWrite body = new();

        context.Response.Body = body;

        CancelObservedInference inference = new(heartbeat: false);

        Task writing = InferenceExecuteWriter.WriteStreamAsync(context, inference, new PingRequest("prompt"),
            CancellationToken.None, heartbeatInterval: TimeSpan.Zero);

        try
        {
            CancellationToken firstWrite = await body.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await disconnected.CancelAsync();

            Assert.False(firstWrite.IsCancellationRequested);

            body.Release.TrySetResult();

            await inference.WaitingForFinish.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(inference.Cancelled.Task.IsCompleted);

            inference.Finish.TrySetResult();

            await writing.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, inference.Calls);

            Assert.Contains("finished", Encoding.UTF8.GetString(body.ToArray()), StringComparison.Ordinal);

            Assert.True(TurnContextGuards.IsIdempotencyTerminal(context));
        }
        finally
        {
            body.Release.TrySetResult();

            inference.Finish.TrySetResult();

            await writing.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class StartedResponseFeature : HttpResponseFeature
    {
        public bool Started { get; set; }

        public override bool HasStarted => Started;
    }

    private sealed class HeldResponseWrite : MemoryStream
    {
        public TaskCompletionSource<CancellationToken> FirstWrite { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (FirstWrite.TrySetResult(cancellationToken))
            {
                await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class CancelObservedInference(bool heartbeat) : IArcanumIntelligenceProvider
    {
        public int Calls { get; private set; }

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource WaitingForFinish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Result<PromptTurnResult>> ExecutePromptAsync(
            PingRequest request, ArcanumInvocationContext invocationContext, CancellationToken cancellationToken,
            InferenceAuditContext? auditContext = null) => throw new NotSupportedException();

        public async IAsyncEnumerable<IntelligenceEvent> StreamPromptAsync(
            PingRequest request, ArcanumInvocationContext invocationContext,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
            InferenceAuditContext? auditContext = null)
        {
            Calls++;

            using CancellationTokenRegistration diagnostic = cancellationToken.Register(() => Cancelled.TrySetResult());

            try
            {
                if (!heartbeat)
                {
                    yield return new IntelligenceEvent(IntelligenceEventType.Token, "partial-output");
                }

                WaitingForFinish.TrySetResult();

                await Finish.Task.WaitAsync(cancellationToken);

                yield return new IntelligenceEvent(IntelligenceEventType.Result, "finished");
            }
            finally
            {
                if (cancellationToken.IsCancellationRequested) Cancelled.TrySetResult();
            }
        }
    }

    private sealed class StoppingLifetime(CancellationToken stopping) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => stopping;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => throw new NotSupportedException();
    }

    private sealed class BlockingStreamIntelligenceProvider(bool emitPartialOutput = false) : IArcanumIntelligenceProvider
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CancellationObserved { get; private set; }

        public Task<Result<PromptTurnResult>> ExecutePromptAsync(
            PingRequest request,
            ArcanumInvocationContext invocationContext,
            CancellationToken cancellationToken,
            InferenceAuditContext? auditContext = null) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<IntelligenceEvent> StreamPromptAsync(
            PingRequest request,
            ArcanumInvocationContext invocationContext,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
            InferenceAuditContext? auditContext = null)
        {
            if (emitPartialOutput)
            {
                yield return new IntelligenceEvent(IntelligenceEventType.Token, "partial-output");
            }

            Entered.SetResult();

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancellationObserved = true;
                throw;
            }

            yield break;
        }
    }

    private sealed class ThrowingStream : Stream
    {
        // One-shot: the next write throws IOException, then the flag auto-resets so any
        // subsequent write (e.g. an error frame written by the general catch) is captured
        // into CapturedWrittenText. This lets a disconnect test distinguish "the disconnect
        // catch suppressed the error frame" (empty captures) from "the general catch wrote
        // an error frame to a dead socket" (non-empty captures).
        public bool ThrowOnNextWrite { get; set; }

        public int WritesAttempted { get; private set; }

        public List<string> CapturedWrittenText { get; } = new();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => 0;

        public override long Position { get; set; }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => 0;

        public override long Seek(long offset, SeekOrigin origin) => 0;

        public override void SetLength(long value)
        {
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            WritesAttempted++;

            if (ThrowOnNextWrite)
            {
                ThrowOnNextWrite = false;

                throw new IOException("write failed");
            }

            CapturedWrittenText.Add(System.Text.Encoding.UTF8.GetString(buffer, offset, count));
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WritesAttempted++;

            if (ThrowOnNextWrite)
            {
                ThrowOnNextWrite = false;

                return new ValueTask(Task.FromException(new IOException("write failed")));
            }

            CapturedWrittenText.Add(System.Text.Encoding.UTF8.GetString(buffer.Span));

            return default;
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Entries);

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(
            List<(LogLevel Level, Exception? Exception, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                entries.Add((logLevel, exception, formatter(state, exception)));
            }
        }
    }

    private sealed class RecordingSerilogSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}

/// <summary>
/// POST /api/intelligence/ping through the real host — the buffered failure/success envelope
/// contract this route builds inline, replacing the deleted InferenceExecuteWriter.WriteBufferedAsync
/// (no production caller) and the two dead tests that exercised it directly.
/// </summary>
[Collection("ApiHost")]
public sealed class InferenceExecuteWriterBufferedRouteTests
{
    private readonly ArcanumWebApplicationFactory _factory;

    public InferenceExecuteWriterBufferedRouteTests(ArcanumWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [SkippableFact]
    public async Task PostPing_ProviderFails_ReturnsMappedFailureStatusAndEnvelope()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        HttpClient client = _factory.CreateAuthenticatedClient();

        // Connection.Unreachable maps to 503, not the mapper's 500 fallback — deliberately not the
        // default arm, so this test cannot pass against a handler that hardcodes its failure status.
        _factory.FakeIntelligence.NextFailure = new Error(ErrorCodes.Connection.Unreachable, "provider unreachable");

        PingRequest request = new(Prompt: "buffered failure probe");

        string payload = JsonSerializer.Serialize(request, ArcanumJsonContext.Default.PingRequest);

        HttpResponseMessage response = await client.PostAsync(
            "/api/intelligence/ping",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);

        string body = await response.Content.ReadAsStringAsync();

        using JsonDocument doc = JsonDocument.Parse(body);

        Assert.False(doc.RootElement.GetProperty("isSuccess").GetBoolean());

        _factory.FakeIntelligence.NextFailure = null;
    }

    [SkippableFact]
    public async Task PostPing_ProviderSucceeds_ReturnsOkWithHandlerOutput()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        HttpClient client = _factory.CreateAuthenticatedClient();

        _factory.FakeIntelligence.NextFailure = null;

        _factory.FakeIntelligence.NextText = "buffered-success-probe-output";

        PingRequest request = new(Prompt: "buffered success probe");

        string payload = JsonSerializer.Serialize(request, ArcanumJsonContext.Default.PingRequest);

        HttpResponseMessage response = await client.PostAsync(
            "/api/intelligence/ping",
            new StringContent(payload, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string body = await response.Content.ReadAsStringAsync();

        Assert.Contains("buffered-success-probe-output", body, StringComparison.Ordinal);
    }
}
