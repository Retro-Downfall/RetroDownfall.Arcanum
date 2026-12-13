using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

    private sealed class HeldInference : IArcanumIntelligenceProvider
    {
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseNaturally { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AllowSettlement { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _dispatches;

        public int Dispatches => Volatile.Read(ref _dispatches);

        public Task<Result<PromptTurnResult>> ExecutePromptAsync(
            PingRequest request, ArcanumInvocationContext invocationContext,
            CancellationToken cancellationToken, InferenceAuditContext? auditContext = null)
        {
            throw new NotSupportedException();
        }

        public async IAsyncEnumerable<IntelligenceEvent> StreamPromptAsync(
            PingRequest request, ArcanumInvocationContext invocationContext,
            [EnumeratorCancellation] CancellationToken cancellationToken, InferenceAuditContext? auditContext = null)
        {
            Interlocked.Increment(ref _dispatches);

            try
            {
                yield return new IntelligenceEvent(IntelligenceEventType.Status, "Test provider is active.");

                await ReleaseNaturally.Task.WaitAsync(cancellationToken);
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
