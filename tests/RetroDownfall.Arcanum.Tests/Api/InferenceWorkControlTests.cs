using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Api;

[Collection("ApiHost")]
public sealed class InferenceWorkControlTests
{
    [SkippableFact]
    public async Task A_second_client_can_stop_exact_keyed_work_and_retry_does_not_dispatch_again()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        HeldInference inference = new();

        await using ArcanumWebApplicationFactory factory = new()
        {
            ServiceOverrides = services =>
            {
                services.RemoveAll<IArcanumIntelligenceProvider>();

                services.AddSingleton<IArcanumIntelligenceProvider>(inference);
            },
        };

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient operatorClient = factory.CreateAuthenticatedClient();

        using HttpClient anonymousClient = factory.CreateClient();

        using CancellationTokenSource testDeadline = new(TimeSpan.FromSeconds(20));

        CancellationToken ct = testDeadline.Token;

        try
        {
            using HttpRequestMessage start = NewKeyedTurn();

            using HttpResponseMessage active = await sender.SendAsync(start, HttpCompletionOption.ResponseHeadersRead, ct);

            Assert.Equal(HttpStatusCode.OK, active.StatusCode);

            Assert.True(active.Headers.TryGetValues("X-Arcanum-Work-Id", out IEnumerable<string>? ids),
                "The native inference stream did not return its authoritative work ID.");

            Guid workId = Guid.Parse(Assert.Single(ids!));

            string workUrl = $"/api/intelligence/work/{workId:D}";

            Assert.Equal("running", await ReadStateAsync(operatorClient, workUrl, ct));

            using HttpResponseMessage unauthorized = await anonymousClient.PostAsync(workUrl + "/stop", null, ct);

            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

            using HttpResponseMessage wrong = await operatorClient.PostAsync(
                $"/api/intelligence/work/{Guid.NewGuid():D}/stop", null, ct);

            Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);

            Assert.False(inference.CancellationObserved.Task.IsCompleted);

            using HttpResponseMessage stop = await operatorClient.PostAsync(workUrl + "/stop", null, ct);

            Assert.Equal(HttpStatusCode.OK, stop.StatusCode);

            Assert.Equal("stopRequested", await ReadStateAsync(stop, ct));

            await inference.CancellationObserved.Task.WaitAsync(ct);

            Assert.Equal("stopRequested", await ReadStateAsync(operatorClient, workUrl, ct));

            using HttpResponseMessage repeatStop = await operatorClient.PostAsync(workUrl + "/stop", null, ct);

            Assert.Equal(HttpStatusCode.OK, repeatStop.StatusCode);

            Assert.Equal("stopRequested", await ReadStateAsync(repeatStop, ct));

            inference.AllowSettlement.TrySetResult();

            string stream = await active.Content.ReadAsStringAsync(ct);

            Assert.Contains("Hub.InferenceStopped", stream, StringComparison.Ordinal);

            using HttpRequestMessage retry = NewKeyedTurn();

            using HttpResponseMessage replay = await sender.SendAsync(retry, ct);

            Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);

            Assert.Contains("Hub.InferenceStopped", await replay.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

            Assert.Equal(1, inference.Dispatches);

            Assert.Equal("stopped", await ReadStateAsync(operatorClient, workUrl, ct));
        }
        finally
        {
            inference.ReleaseNaturally.TrySetResult();

            inference.AllowSettlement.TrySetResult();
        }
    }

    [SkippableFact]
    public async Task End_of_stream_without_a_terminal_result_is_interrupted()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        HeldInference inference = new();

        TaskCompletionSource responseCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using ArcanumWebApplicationFactory factory = new()
        {
            ServiceOverrides = services =>
            {
                services.RemoveAll<IArcanumIntelligenceProvider>();

                services.AddSingleton<IArcanumIntelligenceProvider>(inference);
            },
            BeforeEndpoint = async (context, next) =>
            {
                if (context.Request.Path == "/api/intelligence/ping-stream")
                {
                    context.Response.OnCompleted(() =>
                    {
                        responseCompleted.TrySetResult();

                        return Task.CompletedTask;
                    });
                }

                await next(context);
            },
        };

        using HttpClient client = factory.CreateAuthenticatedClient();

        using CancellationTokenSource testDeadline = new(TimeSpan.FromSeconds(20));

        inference.AllowSettlement.TrySetResult();

        inference.ReleaseNaturally.TrySetResult();

        using HttpResponseMessage response = await client.PostAsync("/api/intelligence/ping-stream",
            JsonContent.Create(new PingRequest("stream ending without a result"), ArcanumJsonContext.Default.PingRequest),
            testDeadline.Token);

        Guid workId = Guid.Parse(Assert.Single(response.Headers.GetValues("X-Arcanum-Work-Id")));

        await responseCompleted.Task.WaitAsync(testDeadline.Token);

        Assert.Equal("interrupted", await ReadStateAsync(client, $"/api/intelligence/work/{workId:D}", testDeadline.Token));
    }

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Buffered_work_is_discoverable_and_stoppable_while_inference_is_blocked(bool keyed, bool cleanupFault)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        HeldInference inference = new() { ThrowOnCancellationCleanup = cleanupFault };

        TaskCompletionSource responseCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using ArcanumWebApplicationFactory factory = CreateFactory(inference);

        factory.BeforeEndpoint = async (context, next) =>
        {
            if (context.Request.Path == "/api/intelligence/ping")
            {
                context.Response.OnCompleted(() =>
                {
                    responseCompleted.TrySetResult();

                    return Task.CompletedTask;
                });
            }

            await next(context);
        };

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient controller = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));

        CancellationToken ct = deadline.Token;

        HttpRequestMessage NewRequest()
        {
            HttpRequestMessage request = new(HttpMethod.Post, "/api/intelligence/ping")
            {
                Content = JsonContent.Create(new PingRequest("hold buffered inference"), ArcanumJsonContext.Default.PingRequest),
            };

            if (keyed) request.Headers.Add("Idempotency-Key", "buffered-exact-work");

            return request;
        }

        using HttpRequestMessage start = NewRequest();

        Task<HttpResponseMessage> pending = sender.SendAsync(start, ct);

        try
        {
            await inference.DispatchStarted.Task.WaitAsync(ct);

            using HttpResponseMessage list = await controller.GetAsync("/api/intelligence/work", ct);

            ApiResponse<InferenceWorkStatusDto[]>? response = await list.Content.ReadFromJsonAsync(
                ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDtoArray, ct);

            InferenceWorkStatusDto work = Assert.Single(response!.Data!);

            Assert.Equal("running", work.State);

            string path = $"/api/intelligence/work/{work.WorkId:D}";

            using HttpResponseMessage stop = await controller.PostAsync(path + "/stop", null, ct);

            Assert.Equal("stopRequested", await ReadStateAsync(stop, ct));

            await inference.CancellationObserved.Task.WaitAsync(ct);

            Assert.False(pending.IsCompleted);

            inference.AllowSettlement.TrySetResult();

            using HttpResponseMessage stopped = await pending;

            Assert.Equal(HttpStatusCode.Conflict, stopped.StatusCode);

            Assert.Contains("Hub.InferenceStopped", await stopped.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

            Assert.Equal(work.WorkId, Guid.Parse(Assert.Single(stopped.Headers.GetValues("X-Arcanum-Work-Id"))));

            await responseCompleted.Task.WaitAsync(ct);

            if (keyed)
            {
                using HttpRequestMessage retry = NewRequest();

                using HttpResponseMessage replay = await sender.SendAsync(retry, ct);

                Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);

                Assert.Contains("Hub.InferenceStopped", await replay.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
            }

            Assert.Equal(1, inference.Dispatches);

            Assert.Equal("stopped", await ReadStateAsync(controller, path, ct));
        }
        finally
        {
            inference.ReleaseNaturally.TrySetResult();

            inference.AllowSettlement.TrySetResult();

            using HttpResponseMessage _ = await pending.ConfigureAwait(false);
        }
    }

    [SkippableFact]
    public async Task A_silent_stream_is_discoverable_by_submission_before_its_first_frame()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        HeldInference inference = new() { EmitStatus = false };

        await using ArcanumWebApplicationFactory factory = CreateFactory(inference);

        using HttpClient client = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));

        CancellationToken ct = deadline.Token;

        Guid submission = Guid.NewGuid();

        using HttpRequestMessage start = NewKeyedTurn();

        start.Headers.Add("X-Arcanum-Submission-Id", submission.ToString("D"));

        Task<HttpResponseMessage> pending = client.SendAsync(start, HttpCompletionOption.ResponseHeadersRead, ct);

        try
        {
            await inference.DispatchStarted.Task.WaitAsync(ct);

            using HttpResponseMessage list = await client.GetAsync("/api/intelligence/work", ct);

            using JsonDocument body = JsonDocument.Parse(await list.Content.ReadAsStringAsync(ct));

            JsonElement work = Assert.Single(body.RootElement.GetProperty("data").EnumerateArray());

            Assert.Equal(submission, work.GetProperty("submissionId").GetGuid());

            Guid workId = work.GetProperty("workId").GetGuid();

            Assert.NotEqual(submission, workId);

            using HttpResponseMessage stopped = await client.PostAsync($"/api/intelligence/work/{workId:D}/stop", null, ct);

            Assert.Equal("stopRequested", await ReadStateAsync(stopped, ct));

            await inference.CancellationObserved.Task.WaitAsync(ct);

            inference.AllowSettlement.TrySetResult();

            using HttpResponseMessage original = await pending;

            Assert.Equal(workId, Guid.Parse(Assert.Single(original.Headers.GetValues("X-Arcanum-Work-Id"))));
        }
        finally
        {
            inference.ReleaseNaturally.TrySetResult();

            inference.AllowSettlement.TrySetResult();

            using HttpResponseMessage _ = await pending.ConfigureAwait(false);
        }
    }

    [SkippableFact]
    public async Task Provider_exception_settles_as_failed_and_late_stop_returns_that_outcome()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        HeldInference inference = new() { ThrowOnRelease = true };

        await using ArcanumWebApplicationFactory factory = CreateFactory(inference);

        using HttpClient client = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));

        CancellationToken ct = deadline.Token;

        inference.AllowSettlement.TrySetResult();

        inference.ReleaseNaturally.TrySetResult();

        using HttpRequestMessage start = NewKeyedTurn();

        using HttpResponseMessage response = await client.SendAsync(start, ct);

        Assert.Contains("Hub.Error", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

        Guid workId = Guid.Parse(Assert.Single(response.Headers.GetValues("X-Arcanum-Work-Id")));

        using HttpResponseMessage stop = await client.PostAsync($"/api/intelligence/work/{workId:D}/stop", null, ct);

        Assert.Equal("failed", await ReadStateAsync(stop, ct));
    }

    [Fact]
    public async Task Stop_closes_attempt_admission_before_linked_cancellation_callbacks_run()
    {
        InferenceWorkRegistry registry = new(TimeProvider.System, NullLogger<InferenceWorkRegistry>.Instance);

        InferenceWorkRegistry.Work work = registry.Begin(new PingRequest("held work"));

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(work.StopToken);

        TaskCompletionSource callbackStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource releaseCallback = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using CancellationTokenRegistration registration = work.StopToken.Register(() =>
        {
            callbackStarted.TrySetResult();

            releaseCallback.Task.GetAwaiter().GetResult();
        });

        try
        {
            Assert.Equal("stopRequested", registry.Stop(work.Id)!.State);

            await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(linked.IsCancellationRequested);

            Exception? error = await Record.ExceptionAsync(async () =>
            {
                await using InferenceWorkAttempt attempt = work.BeginAttempt(null, linked.Token);
            });

            Assert.IsAssignableFrom<OperationCanceledException>(error);
        }
        finally
        {
            releaseCallback.TrySetResult();

            await work.SettleAsync();
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Inbox_routes_distinguish_an_unknown_work_from_an_empty_or_closed_inbox(bool post)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        await using ArcanumWebApplicationFactory factory = new();

        using HttpClient client = factory.CreateAuthenticatedClient();

        string path = $"/api/intelligence/work/{Guid.NewGuid():D}/messages";

        using HttpResponseMessage response = post
            ? await client.PostAsync(path, JsonContent.Create(
                new InferenceWorkMessageRequest(Guid.NewGuid(), new PingRequest("unknown target")),
                ArcanumJsonContext.Default.InferenceWorkMessageRequest))
            : await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        Assert.Contains("Hub.InferenceWorkNotFound", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task Correction_and_stop_win_their_turn_while_a_tool_effect_is_still_blocked()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        HeldToolInference inference = new();

        await using ArcanumWebApplicationFactory factory = CreateFactory(inference);

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient controller = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));

        CancellationToken ct = deadline.Token;

        using HttpRequestMessage start = NewKeyedTurn();

        using HttpResponseMessage active = await sender.SendAsync(start, HttpCompletionOption.ResponseHeadersRead, ct);

        try
        {
            Guid workId = Guid.Parse(Assert.Single(active.Headers.GetValues("X-Arcanum-Work-Id")));

            string workUrl = $"/api/intelligence/work/{workId:D}";

            InferenceWorkMessageRequest correction = new(Guid.NewGuid(), new PingRequest("change the next step"));

            using HttpResponseMessage accepted = await controller.PostAsync(workUrl + "/messages",
                JsonContent.Create(correction, ArcanumJsonContext.Default.InferenceWorkMessageRequest), ct);

            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

            ApiResponse<InferenceWorkMessageReceiptDto>? pending = await accepted.Content.ReadFromJsonAsync(
                ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageReceiptDto, ct);

            Assert.Equal(InferenceWorkMessageStates.Pending, pending!.Data!.State);

            Assert.False(inference.CancellationObserved.Task.IsCompleted);

            using HttpResponseMessage stop = await controller.PostAsync(workUrl + "/stop", null, ct);

            Assert.Equal("stopRequested", await ReadStateAsync(stop, ct));

            await inference.CancellationObserved.Task.WaitAsync(ct);

            Assert.Equal("stopRequested", await ReadStateAsync(controller, workUrl, ct));

            inference.Release.TrySetResult();

            Assert.Contains(ErrorCodes.Hub.InferenceStopped, await active.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

            ApiResponse<InferenceWorkMessageReceiptDto>? receipt = await controller.GetFromJsonAsync(
                $"{workUrl}/messages/{correction.MessageId:D}", ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageReceiptDto, ct);

            Assert.Equal(InferenceWorkMessageStates.Held, receipt!.Data!.State);

            Assert.Equal(1, inference.Dispatches);
        }
        finally
        {
            inference.Release.TrySetResult();
        }
    }

    private static ArcanumWebApplicationFactory CreateFactory(IArcanumIntelligenceProvider inference) => new()
    {
        ServiceOverrides = services =>
        {
            services.RemoveAll<IArcanumIntelligenceProvider>();

            services.AddSingleton<IArcanumIntelligenceProvider>(inference);
        },
    };

    private static HttpRequestMessage NewKeyedTurn()
    {
        HttpRequestMessage request = new(HttpMethod.Post, "/api/intelligence/ping-stream")
        {
            Content = JsonContent.Create(new PingRequest("hold for a second client"), ArcanumJsonContext.Default.PingRequest),
        };

        request.Headers.Add("Idempotency-Key", "held-inference-stop");

        return request;
    }

    private static async Task<string?> ReadStateAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.GetAsync(url, cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return await ReadStateAsync(response, cancellationToken);
    }

    private static async Task<string?> ReadStateAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);

        using JsonDocument json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        return json.RootElement.GetProperty("data").GetProperty("state").GetString();
    }

    private sealed class HeldToolInference : IArcanumIntelligenceProvider
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Dispatches { get; private set; }

        public Task<Result<PromptTurnResult>> ExecutePromptAsync(
            PingRequest request, ArcanumInvocationContext context, CancellationToken cancellationToken,
            InferenceAuditContext? auditContext = null) => throw new NotSupportedException();

        public async IAsyncEnumerable<IntelligenceEvent> StreamPromptAsync(
            PingRequest request, ArcanumInvocationContext context, [EnumeratorCancellation] CancellationToken cancellationToken,
            InferenceAuditContext? auditContext = null)
        {
            Dispatches++;

            InferenceWorkAttempt attempt = InferenceWorkAttempt.Current!;

            using InferenceWorkAttempt.ToolEffect effect = attempt.BeginToolEffect();

            attempt.Arm();

            using CancellationTokenRegistration observer = cancellationToken.Register(() => CancellationObserved.TrySetResult());

            yield return new IntelligenceEvent(IntelligenceEventType.Status, "Test tool effect is active.");

            await Release.Task;

            effect.MarkSettled();

            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private sealed class HeldInference : IArcanumIntelligenceProvider
    {
        public bool EmitStatus { get; init; } = true;

        public bool ThrowOnRelease { get; init; }

        public bool ThrowOnCancellationCleanup { get; init; }

        public TaskCompletionSource DispatchStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseNaturally { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AllowSettlement { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _dispatches;

        public int Dispatches => Volatile.Read(ref _dispatches);

        public async Task<Result<PromptTurnResult>> ExecutePromptAsync(
            PingRequest request, ArcanumInvocationContext invocationContext,
            CancellationToken cancellationToken, InferenceAuditContext? auditContext = null)
        {
            Interlocked.Increment(ref _dispatches);

            DispatchStarted.TrySetResult();

            try
            {
                await ReleaseNaturally.Task.WaitAsync(cancellationToken);

                return new Error(ErrorCodes.Validation.InvalidPrompt, "Test provider released without a result.");
            }
            finally
            {
                if (cancellationToken.IsCancellationRequested) CancellationObserved.TrySetResult();

                await AllowSettlement.Task;

                if (ThrowOnCancellationCleanup && cancellationToken.IsCancellationRequested)
                {
                    throw new IOException("Test provider cleanup failed after cancellation.");
                }
            }
        }

        public async IAsyncEnumerable<IntelligenceEvent> StreamPromptAsync(
            PingRequest request, ArcanumInvocationContext invocationContext,
            [EnumeratorCancellation] CancellationToken cancellationToken, InferenceAuditContext? auditContext = null)
        {
            Interlocked.Increment(ref _dispatches);

            try
            {
                DispatchStarted.TrySetResult();

                if (EmitStatus) yield return new IntelligenceEvent(IntelligenceEventType.Status, "Test provider is active.");

                await ReleaseNaturally.Task.WaitAsync(cancellationToken);

                if (ThrowOnRelease) throw new InvalidOperationException("test provider exception");
            }
            finally
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    CancellationObserved.TrySetResult();
                }

                await AllowSettlement.Task;
            }
        }
    }
}
