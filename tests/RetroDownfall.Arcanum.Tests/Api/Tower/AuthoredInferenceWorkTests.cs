using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Intelligence.Spells;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Api.Tower;

[Collection("ApiHost")]
public sealed class AuthoredInferenceWorkTests
{
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Authored_execution_can_be_discovered_and_stopped_without_enabling_busy_send(bool spell, bool stream)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        HeldAuthoredInference inference = new();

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
                if (context.Request.Headers.ContainsKey(ArcanumApiHeaders.IdempotencyKey))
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

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient operatorClient = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));

        CancellationToken ct = deadline.Token;

        string endpoint = await CreateExecuteRouteAsync(factory, sender, spell, stream, ct);

        string key = Guid.NewGuid().ToString("N");

        using HttpRequestMessage start = CreateExecution();

        Task<HttpResponseMessage> sending = sender.SendAsync(start, HttpCompletionOption.ResponseHeadersRead, ct);

        try
        {
            await inference.Entered.Task.WaitAsync(ct);

            using HttpResponseMessage listed = await operatorClient.GetAsync("/api/intelligence/work", ct);

            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);

            ApiResponse<InferenceWorkStatusDto[]>? found = await listed.Content.ReadFromJsonAsync(
                ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDtoArray, ct);

            InferenceWorkStatusDto active = Assert.Single(Assert.IsType<InferenceWorkStatusDto[]>(found?.Data));

            Assert.Equal("running", active.State);

            string target = $"/api/intelligence/work/{active.WorkId:D}";

            using HttpResponseMessage rejected = await operatorClient.PostAsJsonAsync(target + "/messages",
                new InferenceWorkMessageRequest(Guid.NewGuid(), new PingRequest("busy correction")),
                ArcanumJsonContext.Default.InferenceWorkMessageRequest, ct);

            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);

            Assert.Contains(ErrorCodes.Hub.InferenceWorkInputClosed, await rejected.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

            using HttpResponseMessage stop = await operatorClient.PostAsync(target + "/stop", null, ct);

            Assert.Equal(HttpStatusCode.OK, stop.StatusCode);

            ApiResponse<InferenceWorkStatusDto>? requested = await stop.Content.ReadFromJsonAsync(
                ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto, ct);

            Assert.Equal("stopRequested", requested?.Data?.State);

            await inference.StopObserved.Task.WaitAsync(ct);

            inference.AllowSettlement.TrySetResult();

            using HttpResponseMessage original = await sending;

            if (!stream) Assert.Equal(HttpStatusCode.Conflict, original.StatusCode);

            Assert.Equal(active.WorkId, Guid.Parse(Assert.Single(original.Headers.GetValues(ArcanumApiHeaders.InferenceWorkId))));

            Assert.Contains(ErrorCodes.Hub.InferenceStopped, await original.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

            await responseCompleted.Task.WaitAsync(ct);

            using HttpRequestMessage repeat = CreateExecution();

            using HttpResponseMessage replay = await sender.SendAsync(repeat, ct);

            Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);

            Assert.Contains(ErrorCodes.Hub.InferenceStopped, await replay.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

            Assert.Equal(1, inference.Dispatches);

            ApiResponse<InferenceWorkStatusDto>? settled = await operatorClient.GetFromJsonAsync(
                target, ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto, ct);

            Assert.Equal("stopped", settled?.Data?.State);
        }
        finally
        {
            inference.ReleaseNaturally.TrySetResult();

            inference.AllowSettlement.TrySetResult();

            using HttpResponseMessage finished = await sending;
        }

        HttpRequestMessage CreateExecution()
        {
            HttpContent content = spell
                ? JsonContent.Create(new SpellExecuteRequest("authored spell"), ArcanumJsonContext.Default.SpellExecuteRequest)
                : JsonContent.Create(new PromptExecuteRequest("authored prompt"), ArcanumJsonContext.Default.PromptExecuteRequest);

            HttpRequestMessage execution = new(HttpMethod.Post, endpoint) { Content = content };

            execution.Headers.Add(ArcanumApiHeaders.IdempotencyKey, key);

            return execution;
        }
    }

    private static async Task<string> CreateExecuteRouteAsync(ArcanumWebApplicationFactory factory, HttpClient client,
        bool spell, bool stream, CancellationToken ct)
    {
        string action = stream ? "execute-stream" : "execute";

        if (spell)
        {
            string name = $"controlled-spell-{Guid.NewGuid():N}";

            string directory = Path.Combine(factory.TempHome, name);

            Directory.CreateDirectory(directory);

            await File.WriteAllTextAsync(Path.Combine(directory, "SPELL.md"), $"# {name}\n\n---\n\nTest spell.", ct);

            return $"/api/spells/{name}/{action}?workspace={Uri.EscapeDataString(factory.TempHome)}";
        }

        CreatePromptRequest request = new($"controlled-prompt-{Guid.NewGuid():N}", "1.0.0", "Hello",
            null, [], null, null, null, null, null, null, null, null);

        using HttpResponseMessage created = await client.PostAsJsonAsync(
            "/api/prompts", request, ArcanumJsonContext.Default.CreatePromptRequest, ct);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        ApiResponse<PromptDetailDto>? prompt = await created.Content.ReadFromJsonAsync(
            ArcanumJsonContext.Default.ApiResponsePromptDetailDto, ct);

        Guid id = Assert.IsType<PromptDetailDto>(prompt?.Data).Id;

        return $"/api/prompts/{id:D}/{action}";
    }

    private sealed class HeldAuthoredInference : IArcanumIntelligenceProvider
    {
        private int _dispatches;

        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource StopObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource ReleaseNaturally { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource AllowSettlement { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int Dispatches => Volatile.Read(ref _dispatches);

        public async Task<Result<PromptTurnResult>> ExecutePromptAsync(
            PingRequest request, ArcanumInvocationContext invocationContext,
            CancellationToken cancellationToken, InferenceAuditContext? auditContext = null)
        {
            await HoldAsync(cancellationToken);

            return new Error(ErrorCodes.Hub.Error, "Test execution released.");
        }

        public async IAsyncEnumerable<IntelligenceEvent> StreamPromptAsync(
            PingRequest request, ArcanumInvocationContext invocationContext,
            [EnumeratorCancellation] CancellationToken cancellationToken, InferenceAuditContext? auditContext = null)
        {
            await HoldAsync(cancellationToken);

            yield break;
        }

        private async Task HoldAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _dispatches);

            Entered.TrySetResult();

            try
            {
                await ReleaseNaturally.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                if (cancellationToken.IsCancellationRequested) StopObserved.TrySetResult();

                await AllowSettlement.Task;
            }
        }
    }
}
