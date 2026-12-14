using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Api;

[Collection("ApiHost")]
public sealed class InferenceWorkDraftRecoveryTests
{
    [SkippableTheory]
    [InlineData("held")]
    [InlineData("interrupted")]
    [InlineData("failed")]
    public async Task Exact_retained_draft_preserves_input_and_cannot_be_cached(string state)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        const string text = "  Keep my correction, including the original spacing.\n";

        await using ArcanumWebApplicationFactory factory = new();

        using HttpClient client = factory.CreateAuthenticatedClient();

        using HttpClient anonymous = factory.CreateClient();

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();

        ISessionInputStore store = scope.ServiceProvider.GetRequiredService<ISessionInputStore>();

        SessionInputTarget target = new(Guid.NewGuid(), null);

        Guid message = Guid.NewGuid();

        var input = new SessionInputPayload(
            new PingRequest(text, AttachedFiles: [new("spec.txt", "frozen content")]), []);

        Assert.True((await store.AcceptAsync(target, message, Digest(), input, default)).IsSuccess);

        switch (state)
        {
            case "held":
                Assert.True((await store.HoldPendingAsync(target.WorkId, default)).IsSuccess);
                break;
            case "interrupted":
                Assert.True((await store.InterruptPendingAsync(target.WorkId, default)).IsSuccess);
                break;
            default:
                Assert.True((await store.FailPendingAsync(target, message, default)).IsSuccess);
                break;
        }

        string url = DraftUrl(target.WorkId, message);

        using HttpResponseMessage denied = await anonymous.GetAsync(url);

        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using HttpResponseMessage wrongWork = await client.GetAsync(DraftUrl(Guid.NewGuid(), message));

        Assert.Equal(HttpStatusCode.NotFound, wrongWork.StatusCode);

        using HttpResponseMessage response = await client.GetAsync(url);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.True(response.Headers.CacheControl?.Private);

        Assert.True(response.Headers.CacheControl?.NoStore);

        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        JsonElement data = document.RootElement.GetProperty("data");

        JsonElement receipt = data.GetProperty("receipt");

        Assert.Equal(target.WorkId, receipt.GetProperty("workId").GetGuid());

        Assert.Equal(message, receipt.GetProperty("messageId").GetGuid());

        Assert.Equal(state, receipt.GetProperty("state").GetString());

        JsonElement recovered = data.GetProperty("payload").GetProperty("input");

        Assert.Equal(text, recovered.GetProperty("prompt").GetString());

        Assert.Equal("frozen content", recovered.GetProperty("attachedFiles")[0].GetProperty("content").GetString());

        Assert.Equal(state, (await store.ReadStatusAsync(target.WorkId, message, default)).Value!.State);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_and_consumed_input_have_no_recoverable_draft(bool consumed)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        const string text = "not a recoverable draft";

        await using ArcanumWebApplicationFactory factory = new();

        using HttpClient client = factory.CreateAuthenticatedClient();

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();

        ISessionInputStore store = scope.ServiceProvider.GetRequiredService<ISessionInputStore>();

        ISessionTurnBeginStore begin = scope.ServiceProvider.GetRequiredService<ISessionTurnBeginStore>();

        Guid session = (await begin.CreateBoundSessionAsync(CanonicalCampaignContext.GlobalOnly, "draft fixture", default)).Value;

        SessionInputTarget target = new(Guid.NewGuid(), session);

        Guid message = Guid.NewGuid();

        Assert.True((await store.AcceptAsync(target, message, Digest(),
            new SessionInputPayload(new PingRequest(text, SessionId: session), []), default)).IsSuccess);

        if (consumed)
        {
            var receipt = await begin.BeginAssistantReplyFromInputAsync(session, CanonicalCampaignContext.GlobalOnly, text,
                "fixture", new SessionInputConsumption(target.WorkId, message, Guid.NewGuid()), default);

            Assert.True(receipt.IsSuccess, receipt.Error.Message);
        }

        using HttpResponseMessage response = await client.GetAsync(DraftUrl(target.WorkId, message));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);

        Assert.True(response.Headers.CacheControl?.Private);

        Assert.True(response.Headers.CacheControl?.NoStore);

        string json = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain(text, json, StringComparison.Ordinal);

        Assert.DoesNotContain("\"payload\"", json, StringComparison.Ordinal);
    }

    private static CovenantDigest Digest() => new(Enumerable.Repeat((byte)1, 32).ToArray());

    private static string DraftUrl(Guid work, Guid message) =>
        $"/api/intelligence/work/{work:D}/messages/{message:D}/draft";
}
