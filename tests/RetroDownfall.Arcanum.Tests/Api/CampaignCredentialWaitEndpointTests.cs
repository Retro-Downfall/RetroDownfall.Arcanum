using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Tower;
using RetroDownfall.Arcanum.Secrets.Security;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Api;

[Collection("ApiHost")]
public sealed class CampaignCredentialWaitEndpointTests
{
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_stream_reports_credential_progress_before_denial_or_caller_abort(bool abort)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        TimeSpan watchdog = TimeSpan.FromSeconds(10);

        const string route = "/api/intelligence/ping-stream";

        BlockingCampaignCredentialStore credentials = new(abort
            ? OsCredentialStoreResult.Ok(Convert.ToBase64String(new byte[32]))
            : OsCredentialStoreResult.Failed("private operating system evidence"));

        TaskCompletionSource<HttpContext> enteredEndpoint =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource exitedEndpoint = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using ArcanumWebApplicationFactory factory = new()
        {
            ServiceOverrides = services => services.Replace(ServiceDescriptor.Singleton<IOsCredentialStore>(credentials)),
            BeforeEndpoint = async (context, next) =>
            {
                if (context.Request.Path != route)
                {
                    await next(context);

                    return;
                }

                enteredEndpoint.TrySetResult(context);

                try
                {
                    await next(context);
                }
                finally
                {
                    exitedEndpoint.TrySetResult();
                }
            },
        };

        using HttpClient client = factory.CreateAuthenticatedClient();

        await SeedRegisteredCampaignAsync(factory);

        string idempotencyKey = Guid.NewGuid().ToString("N");

        using HttpRequestMessage request = NewRequest();

        Task<HttpResponseMessage> headers = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        try
        {
            await credentials.Entered.WaitAsync(watchdog);

            using HttpResponseMessage response = await headers.WaitAsync(watchdog);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);

            using StreamReader reader = new(await response.Content.ReadAsStreamAsync());

            string? firstLine = await reader.ReadLineAsync().WaitAsync(watchdog);

            using JsonDocument first = JsonDocument.Parse(Assert.IsType<string>(firstLine));

            Assert.Equal("status", first.RootElement.GetProperty("type").GetString());

            Assert.Contains("credential", first.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

            Assert.False(credentials.Released);

            Assert.Equal(0, factory.FakeIntelligence.StreamPromptCallCount);

            if (abort)
            {
                HttpContext context = await enteredEndpoint.Task.WaitAsync(watchdog);

                context.Abort();

                await exitedEndpoint.Task.WaitAsync(watchdog);

                Assert.False(credentials.Released);

                Assert.Equal(0, factory.FakeIntelligence.StreamPromptCallCount);

                return;
            }

            credentials.Release();

            string? terminalLine = await reader.ReadLineAsync().WaitAsync(watchdog);

            using JsonDocument terminal = JsonDocument.Parse(Assert.IsType<string>(terminalLine));

            Assert.Equal("error", terminal.RootElement.GetProperty("type").GetString());

            Assert.Equal(ErrorCodes.Campaign.RootIdentityKeyUnavailable, terminal.RootElement.GetProperty("data").GetString());

            Assert.DoesNotContain("private operating system evidence", terminalLine);

            Assert.Null(await reader.ReadLineAsync().WaitAsync(watchdog));

            using HttpRequestMessage retry = NewRequest();

            using HttpResponseMessage refused = await client.SendAsync(retry).WaitAsync(watchdog);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);

            Assert.Equal("application/json", refused.Content.Headers.ContentType?.MediaType);

            Assert.Contains(ErrorCodes.Campaign.RootIdentityKeyUnavailable, await refused.Content.ReadAsStringAsync());

            Assert.Equal(0, factory.FakeIntelligence.StreamPromptCallCount);
        }
        finally
        {
            credentials.Release();

            using HttpResponseMessage completed = await headers.WaitAsync(watchdog);
        }

        HttpRequestMessage NewRequest()
        {
            HttpRequestMessage message = new(HttpMethod.Post, route)
            {
                Content = JsonContent.Create(
                    new PingRequest("credential wait fixture", WorkingDirectory: factory.TempHome, DisableAllTools: true),
                    ArcanumJsonContext.Default.PingRequest),
            };

            if (!abort)
            {
                message.Headers.Add(ArcanumApiHeaders.IdempotencyKey, idempotencyKey);
            }

            return message;
        }
    }

    [SkippableFact]
    public async Task Exact_stop_settles_the_request_during_a_credential_wait_and_replays_only_the_stop()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        BlockingCampaignCredentialStore credentials = new(
            OsCredentialStoreResult.Ok(Convert.ToBase64String(new byte[32])));

        await using ArcanumWebApplicationFactory factory = new()
        {
            ServiceOverrides = services => services.Replace(ServiceDescriptor.Singleton<IOsCredentialStore>(credentials)),
        };

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient operatorClient = factory.CreateAuthenticatedClient();

        await SeedRegisteredCampaignAsync(factory);

        using CancellationTokenSource testDeadline = new(TimeSpan.FromSeconds(20));

        CancellationToken ct = testDeadline.Token;

        Guid submission = Guid.NewGuid();

        using HttpRequestMessage start = NewRequest();

        Task<HttpResponseMessage> pending = sender.SendAsync(start, HttpCompletionOption.ResponseHeadersRead, ct);

        try
        {
            await credentials.Entered.WaitAsync(ct);

            using HttpResponseMessage response = await pending;

            Guid workId = Guid.Parse(Assert.Single(response.Headers.GetValues(ArcanumApiHeaders.InferenceWorkId)));

            using HttpResponseMessage listed = await operatorClient.GetAsync("/api/intelligence/work", ct);

            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);

            using JsonDocument live = JsonDocument.Parse(await listed.Content.ReadAsStringAsync(ct));

            JsonElement work = Assert.Single(live.RootElement.GetProperty("data").EnumerateArray());

            Assert.Equal(workId, work.GetProperty("workId").GetGuid());

            Assert.Equal("preparing", work.GetProperty("state").GetString());

            Assert.Equal(submission, work.GetProperty("submissionId").GetGuid());

            using HttpResponseMessage stop = await operatorClient.PostAsync(
                $"/api/intelligence/work/{workId:D}/stop", null, ct);

            Assert.Equal(HttpStatusCode.OK, stop.StatusCode);

            string original = await response.Content.ReadAsStringAsync(ct);

            Assert.Contains("credential", original, StringComparison.OrdinalIgnoreCase);

            Assert.Contains(ErrorCodes.Hub.InferenceStopped, original, StringComparison.Ordinal);

            Assert.False(credentials.Released);

            using HttpRequestMessage retry = NewRequest();

            using HttpResponseMessage replay = await sender.SendAsync(retry, ct);

            Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);

            string receipt = await replay.Content.ReadAsStringAsync(ct);

            Assert.Contains(ErrorCodes.Hub.InferenceStopped, receipt, StringComparison.Ordinal);

            Assert.DoesNotContain("credential", receipt, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(0, factory.FakeIntelligence.StreamPromptCallCount);
        }
        finally
        {
            credentials.Release();

            using HttpResponseMessage completed = await pending;
        }

        HttpRequestMessage NewRequest()
        {
            HttpRequestMessage request = new(HttpMethod.Post, "/api/intelligence/ping-stream")
            {
                Content = JsonContent.Create(
                    new PingRequest("stop during credential preparation", WorkingDirectory: factory.TempHome, DisableAllTools: true),
                    ArcanumJsonContext.Default.PingRequest),
            };

            request.Headers.Add(ArcanumApiHeaders.IdempotencyKey, "stop-preparation");

            request.Headers.Add("X-Arcanum-Submission-Id", submission.ToString("D"));

            return request;
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Credential_progress_preserves_late_protection_and_successful_ordinary_replay(bool protectedTurn)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        TimeSpan watchdog = TimeSpan.FromSeconds(10);

        BlockingCampaignCredentialStore credentials = new(
            OsCredentialStoreResult.Ok(Convert.ToBase64String(new byte[32])));

        await using ArcanumWebApplicationFactory factory = new()
        {
            ServiceOverrides = services => services.Replace(ServiceDescriptor.Singleton<IOsCredentialStore>(credentials)),
            SettingsOverride = settings => settings with
            {
                Features = settings.Features with
                {
                    AgentMemoryRecall = false,
                    LongRest = false,
                    CampaignRollups = protectedTurn,
                },
            },
        };

        factory.FakeIntelligence.NextText = "first-result";

        using HttpClient client = factory.CreateAuthenticatedClient();

        await SeedRegisteredCampaignAsync(factory, matchWorkspace: protectedTurn);

        string idempotencyKey = Guid.NewGuid().ToString("N");

        using HttpRequestMessage request = NewRequest();

        Task<HttpResponseMessage> headers = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        try
        {
            await credentials.Entered.WaitAsync(watchdog);

            using HttpResponseMessage response = await headers.WaitAsync(watchdog);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store, private", response.Headers.CacheControl?.ToString());
            Assert.Equal("no-cache", Assert.Single(response.Headers.Pragma).ToString());
            Assert.Equal("0", Assert.Single(response.Content.Headers.GetValues("Expires")));
            Assert.Equal(0, factory.FakeIntelligence.StreamPromptCallCount);

            credentials.Release();

            string first = await response.Content.ReadAsStringAsync().WaitAsync(watchdog);

            Assert.Contains("first-result", first);
            Assert.Equal(1, factory.FakeIntelligence.StreamPromptCallCount);

            factory.FakeIntelligence.NextText = "retry-result";

            using HttpRequestMessage retry = NewRequest();

            using HttpResponseMessage replay = await client.SendAsync(retry).WaitAsync(watchdog);

            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);

            string repeated = await replay.Content.ReadAsStringAsync();

            if (protectedTurn)
            {
                Assert.Contains("retry-result", repeated);
                Assert.Equal(2, factory.FakeIntelligence.StreamPromptCallCount);
                Assert.Equal("no-store, private", replay.Headers.CacheControl?.ToString());
            }
            else
            {
                Assert.Equal(first, repeated);
                Assert.Equal(1, factory.FakeIntelligence.StreamPromptCallCount);
            }
        }
        finally
        {
            credentials.Release();

            using HttpResponseMessage completed = await headers.WaitAsync(watchdog);
        }

        HttpRequestMessage NewRequest()
        {
            HttpRequestMessage message = new(HttpMethod.Post, "/api/intelligence/ping-stream")
            {
                Content = JsonContent.Create(
                    new PingRequest("credential wait fixture", WorkingDirectory: factory.TempHome, DisableAllTools: true),
                    ArcanumJsonContext.Default.PingRequest),
            };

            message.Headers.Add(ArcanumApiHeaders.IdempotencyKey, idempotencyKey);

            return message;
        }
    }

    private static async Task SeedRegisteredCampaignAsync(
        ArcanumWebApplicationFactory factory,
        bool matchWorkspace = false)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();

        Guid campaignId = Guid.NewGuid();

        ArcanumDbContext db = scope.ServiceProvider.GetRequiredService<ArcanumDbContext>();

        db.Campaigns.Add(new Campaign
        {
            Id = campaignId,
            Name = "Credential wait fixture",
            NameLower = "credential wait fixture",
            Path = factory.TempHome,
            Settings = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        await db.SaveChangesAsync();

        var source = scope.ServiceProvider.GetRequiredService<ICovenantConnectionSource>();

        var connection = await source.GetOpenConnectionAsync(CancellationToken.None);

        await using var command = connection.CreateCommand();

        command.CommandText = """
            INSERT INTO campaign_path_identities
                (CampaignId, PolicyVersion, Revision, DisplayPath, Depth, PhysicalIdentityDigest, UpdatedAtUtc)
            VALUES ($campaign, 1, 1, $path, 1, $digest, '2026-11-08T00:00:00.0000000Z');
            """;

        command.Parameters.AddWithValue("$campaign", campaignId);

        command.Parameters.AddWithValue("$path", factory.TempHome);

        byte[] digest = matchWorkspace
            ? Assert.IsType<CovenantDigest>(
                new PhysicalCampaignRootOpener(new FixtureIdentityKey()).IdentifyExact(factory.TempHome)).Bytes
            : new byte[32];

        command.Parameters.AddWithValue("$digest", digest);

        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private sealed class FixtureIdentityKey : ICampaignRootIdentityKeyProvider
    {
        public bool TryCopyRootIdentityKey(Span<byte> destination)
        {
            destination.Clear();

            return true;
        }
    }

    private sealed class BlockingCampaignCredentialStore(OsCredentialStoreResult result)
        : IOsCredentialStore, IOsCredentialPresenceProbe
    {
        private readonly InMemoryOsCredentialStore _otherCredentials = new();

        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsAvailable => true;

        public Task Entered => _entered.Task;

        public bool Released => _release.Task.IsCompleted;

        public void Release() => _release.TrySetResult();

        public OsCredentialStoreStatus ProbePresence(string service, string account) =>
            _otherCredentials.ProbePresence(service, account);

        public OsCredentialStoreResult TryGet(string service, string account)
        {
            if (account != ArcanumCredentialIdentity.CampaignRootIdentityKeyAccount)
            {
                return _otherCredentials.TryGet(service, account);
            }

            _entered.TrySetResult();

            _release.Task.GetAwaiter().GetResult();

            return result;
        }

        public OsCredentialStoreResult Set(string service, string account, string secret) =>
            _otherCredentials.Set(service, account, secret);

        public OsCredentialStoreResult Delete(string service, string account) =>
            _otherCredentials.Delete(service, account);
    }
}
