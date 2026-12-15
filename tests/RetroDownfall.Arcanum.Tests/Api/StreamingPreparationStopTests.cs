using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Intelligence.Spells;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Api;

[Collection("ApiHost")]
public sealed class StreamingPreparationStopTests
{
    [SkippableTheory]
    [InlineData("ping", false, true, true)]
    [InlineData("ping", false, true, false)]
    [InlineData("ping", true, true, true)]
    [InlineData("prompt", false, true, true)]
    [InlineData("spell", false, true, true)]
    [InlineData("ping", false, false, true)]
    public async Task Streaming_preparation_fault_and_stop_report_the_winning_outcome(
        string route, bool sendProgress, bool stopFirst, bool keyed)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        TaskCompletionSource preparationEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource releaseFault = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource responseCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Guid submissionId = Guid.NewGuid();

        string key = Guid.NewGuid().ToString("N");

        await using ArcanumWebApplicationFactory factory = new()
        {
            ServiceOverrides = services => services.Replace(ServiceDescriptor.Scoped<ICanonicalCampaignContextResolver>(
                provider => new FaultingPreparation(preparationEntered, releaseFault,
                    sendProgress ? provider.GetRequiredService<CampaignRootIdentityReadProgress>() : null))),
            BeforeEndpoint = async (context, next) =>
            {
                if (context.Request.Headers.ContainsKey(ArcanumApiHeaders.InferenceSubmissionId))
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

        using HttpClient controller = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));

        CancellationToken ct = deadline.Token;

        string endpoint = await CreateRouteAsync(factory, sender, route, ct);

        using HttpRequestMessage start = NewRequest();

        Task<HttpResponseMessage> sending = sender.SendAsync(start, HttpCompletionOption.ResponseHeadersRead, ct);

        try
        {
            await preparationEntered.Task.WaitAsync(ct);

            ApiResponse<InferenceWorkStatusDto[]>? listed = await controller.GetFromJsonAsync(
                "/api/intelligence/work", ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDtoArray, ct);

            InferenceWorkStatusDto active = Assert.Single(Assert.IsType<InferenceWorkStatusDto[]>(listed?.Data));

            Assert.Equal("preparing", active.State);

            Assert.Equal(submissionId, active.SubmissionId);

            string work = $"/api/intelligence/work/{active.WorkId:D}";

            if (stopFirst)
            {
                using HttpResponseMessage stop = await controller.PostAsync(work + "/stop", null, ct);

                Assert.Equal(HttpStatusCode.OK, stop.StatusCode);

                ApiResponse<InferenceWorkStatusDto>? acknowledged = await stop.Content.ReadFromJsonAsync(
                    ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto, ct);

                Assert.Equal("stopRequested", acknowledged?.Data?.State);

                Assert.False(releaseFault.Task.IsCompleted);
            }

            releaseFault.TrySetResult();

            using HttpResponseMessage response = await sending;

            if (stopFirst)
            {
                if (sendProgress)
                {
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);

                    Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);

                    string body = await response.Content.ReadAsStringAsync(ct);

                    string[] lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);

                    Assert.Equal(2, lines.Length);

                    IntelligenceEvent? first = JsonSerializer.Deserialize(lines[0], ArcanumJsonContext.Default.IntelligenceEvent);

                    Assert.Equal(IntelligenceEventType.Status, first?.Type);

                    IntelligenceEvent? final = JsonSerializer.Deserialize(lines[1], ArcanumJsonContext.Default.IntelligenceEvent);

                    Assert.Equal(IntelligenceEventType.Error, final?.Type);

                    Assert.Equal(ErrorCodes.Hub.InferenceStopped, final?.Data);
                }
                else
                {
                    await AssertStopReceiptAsync(response, ct);
                }

                Assert.Equal(active.WorkId, Guid.Parse(Assert.Single(response.Headers.GetValues(ArcanumApiHeaders.InferenceWorkId))));
            }
            else
            {
                Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

                Assert.DoesNotContain(ErrorCodes.Hub.InferenceStopped, await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
            }

            await responseCompleted.Task.WaitAsync(ct);

            using HttpResponseMessage repeatStop = await controller.PostAsync(work + "/stop", null, ct);

            Assert.Equal(HttpStatusCode.OK, repeatStop.StatusCode);

            ApiResponse<InferenceWorkStatusDto>? settled = await repeatStop.Content.ReadFromJsonAsync(
                ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto, ct);

            Assert.Equal(stopFirst ? "stopped" : "failed", settled?.Data?.State);

            if (stopFirst && keyed)
            {
                using HttpRequestMessage retry = NewRequest();

                using HttpResponseMessage replay = await sender.SendAsync(retry, ct);

                await AssertStopReceiptAsync(replay, ct);
            }

            Assert.Equal(0, factory.FakeIntelligence.StreamPromptCallCount);
        }
        finally
        {
            releaseFault.TrySetResult();

            using HttpResponseMessage completed = await sending;
        }

        HttpRequestMessage NewRequest()
        {
            HttpContent content = route switch
            {
                "prompt" => JsonContent.Create(new PromptExecuteRequest("authored prompt"),
                    ArcanumJsonContext.Default.PromptExecuteRequest),
                "spell" => JsonContent.Create(new SpellExecuteRequest("authored spell"),
                    ArcanumJsonContext.Default.SpellExecuteRequest),
                _ => JsonContent.Create(new PingRequest("hold during preparation"),
                    ArcanumJsonContext.Default.PingRequest),
            };

            HttpRequestMessage request = new(HttpMethod.Post, endpoint) { Content = content };

            request.Headers.Add(ArcanumApiHeaders.InferenceSubmissionId, submissionId.ToString("D"));

            if (keyed) request.Headers.Add(ArcanumApiHeaders.IdempotencyKey, key);

            return request;
        }
    }

    private static async Task AssertStopReceiptAsync(HttpResponseMessage response, CancellationToken ct)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        ApiResponse<string>? receipt = await response.Content.ReadFromJsonAsync(
            ArcanumJsonContext.Default.ApiResponseString, ct);

        Assert.Equal(ErrorCodes.Hub.InferenceStopped, receipt?.Error?.Code);
    }

    private static async Task<string> CreateRouteAsync(
        ArcanumWebApplicationFactory factory, HttpClient sender, string route, CancellationToken ct)
    {
        if (route == "ping")
        {
            return "/api/intelligence/ping-stream";
        }

        if (route == "spell")
        {
            const string name = "preparation-stop-spell";

            string directory = Path.Combine(factory.TempHome, name);

            Directory.CreateDirectory(directory);

            await File.WriteAllTextAsync(Path.Combine(directory, "SPELL.md"), $"# {name}\n\n---\n\nTest spell.", ct);

            return $"/api/spells/{name}/execute-stream?workspace={Uri.EscapeDataString(factory.TempHome)}";
        }

        CreatePromptRequest request = new("preparation-stop-prompt", "1.0.0", "Hello",
            null, [], null, null, null, null, null, null, null, null);

        using HttpResponseMessage response = await sender.PostAsJsonAsync(
            "/api/prompts", request, ArcanumJsonContext.Default.CreatePromptRequest, ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        ApiResponse<PromptDetailDto>? prompt = await response.Content.ReadFromJsonAsync(
            ArcanumJsonContext.Default.ApiResponsePromptDetailDto, ct);

        return $"/api/prompts/{Assert.IsType<PromptDetailDto>(prompt?.Data).Id:D}/execute-stream";
    }

    private sealed class FaultingPreparation(
        TaskCompletionSource entered, TaskCompletionSource release, CampaignRootIdentityReadProgress? progress)
        : ICanonicalCampaignContextResolver
    {
        public async ValueTask<Result<CanonicalCampaignContext>> ResolveAsync(
            CanonicalCampaignResolutionRequest request, CancellationToken cancellationToken)
        {
            if (progress?.OnCredentialWait is { } notify)
            {
                await notify(cancellationToken);
            }

            entered.TrySetResult();

            await release.Task;

            throw new InvalidOperationException("Simulated stream preparation cleanup fault.");
        }
    }
}
