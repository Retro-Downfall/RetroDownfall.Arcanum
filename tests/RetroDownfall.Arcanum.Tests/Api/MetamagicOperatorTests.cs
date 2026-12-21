using System.Net;
using System.Text;
using System.Text.Json;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Api;

[Collection("ApiHost")]
public sealed class MetamagicOperatorTests
{
    [SkippableFact]
    public async Task Only_one_writer_can_select_and_unsigned_evidence_never_qualifies()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        await using var factory = new ArcanumWebApplicationFactory();

        using var client = factory.CreateAuthenticatedClient();

        static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");

        using var invalid = await client.PostAsync("/api/metamagic/qualification", Json("""{"payload":"AQ==","signature":"AQ=="}"""));

        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        Task<HttpResponseMessage> Publish() => client.PostAsync("/api/metamagic/selection",
            Json($$"""{"commandId":"{{Guid.NewGuid()}}","expectedGeneration":0,"action":"ordinary"}"""));

        var replies = await Task.WhenAll(Publish(), Publish());

        using var winner = Assert.Single(replies, r => r.StatusCode == HttpStatusCode.OK);

        using var loser = Assert.Single(replies, r => r.StatusCode == HttpStatusCode.Conflict);
    }

    [SkippableFact]
    public async Task Only_an_authenticated_operator_can_select_and_exact_retries_do_not_advance_generation()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        await using var factory = new ArcanumWebApplicationFactory();

        using var anonymous = factory.CreateClient();

        using var client = factory.CreateAuthenticatedClient();

        const string path = "/api/metamagic";

        using var refused = await anonymous.GetAsync(path);

        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        using var initial = JsonDocument.Parse(await client.GetStringAsync(path));

        Assert.Equal(0, initial.RootElement.GetProperty("data").GetProperty("generation").GetInt64());

        const string select = """{"commandId":"7411a6f8-19f5-4d6a-8231-f91653eee391","expectedGeneration":0,"action":"ordinary"}""";

        static Task<HttpResponseMessage> Publish(HttpClient client, string body) =>
            client.PostAsync("/api/metamagic/selection", new StringContent(body, Encoding.UTF8, "application/json"));

        using var denied = await Publish(anonymous, select);

        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var first = await Publish(client, select);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var retry = await Publish(client, select);

        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);

        using var stale = await Publish(client, select.Replace("7411", "7412", StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        using var conflict = await Publish(client, select.Replace("ordinary", "rollback", StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        using var status = JsonDocument.Parse(await client.GetStringAsync(path));

        Assert.Equal(1, status.RootElement.GetProperty("data").GetProperty("generation").GetInt64());

        Assert.Equal("ordinary", status.RootElement.GetProperty("data").GetProperty("effectiveRevision").GetString());
    }
}
