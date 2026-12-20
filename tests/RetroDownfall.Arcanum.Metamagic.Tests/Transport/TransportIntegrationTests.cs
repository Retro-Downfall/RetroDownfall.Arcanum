using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using static RetroDownfall.Arcanum.Metamagic.Transport;

namespace RetroDownfall.Arcanum.Metamagic;

public sealed class TransportIntegrationTests
{
    private const string Request = """{"model":"sample","messages":[{"role":"user","content":"test"}],"stream":true}""";

    private sealed class ObserveProbe(bool accepted) : IProbe
    {
        public (Dictionary<string, string> Files, string Prompt) Fixture(string marker) => throw new NotSupportedException();

        public bool AllowReply(JsonObject item) => accepted;

        public JsonObject Observe(JsonObject request, string marker) => new() { ["wire"] = new JsonObject() };

        public (JsonObject Checks, JsonObject Costs) InspectArm(JsonObject raw, string mode, string marker,
            byte[] witness, Func<string, JsonObject> fetch) => throw new NotSupportedException();
    }

    [Fact]
    public async Task InstalledHostModelDiscoveryIsNotAnInferenceAttempt()
    {
        await using var provider = await ScriptedProvider.StartAsync("fixture:local",
            (_, _, _, _) => throw new InvalidOperationException("unexpected chat"), default);

        var models = await PayloadAsync(provider.Port, "/v1/models", null, default);

        Assert.Equal("list", models["object"].Text());

        Assert.Equal("fixture:local", Assert.Single(models["data"]!.AsArray())!["id"].Text());

        Assert.Empty(provider.Sends);

        Assert.Null(provider.Error);

        using var client = Client(provider.Port);

        using var unsupported = await client.GetAsync("/unrelated");

        Assert.False(unsupported.IsSuccessStatusCode);

        Assert.Equal("providerRequest", provider.Error);
    }

    [Theory]
    [InlineData(true, true, HttpStatusCode.OK)]
    [InlineData(true, false, HttpStatusCode.Forbidden)]
    [InlineData(false, true, HttpStatusCode.Forbidden)]
    public async Task ObserverWithholdsRejectedOrStaleRepliesButChargesTheAttempt(bool accepted, bool stillOwned,
        HttpStatusCode expected)
    {
        const string marker = "PRIVATE-ANSWER";

        bool owned = true;

        await using var server = await ScriptedProvider.StartAsync("sample", (_, _, _, _) =>
        {
            owned = stillOwned;

            return Task.FromResult(ScriptedProvider.Answer(marker));
        }, default);

        await using var proxy = await ProviderProxy.StartAsync(server.Port, "sample", marker, default, fence: () => owned,
            observe: true, probe: new ObserveProbe(accepted));

        using var client = Client(proxy.Port);

        using var content = new StringContent(Request, Encoding.UTF8, "application/json");

        using var result = await client.PostAsync("/v1/chat/completions", content);

        Assert.Equal(expected, result.StatusCode);

        var response = await result.Content.ReadAsStringAsync();

        Assert.Equal(expected == HttpStatusCode.OK, response.Contains(marker, StringComparison.Ordinal));

        Assert.Equal([0], server.Sends);

        var item = Assert.Single(proxy.Sends)!;

        Assert.True(item["forwarded"].Flag());

        Assert.Equal(200, item["status"].Number());

        Assert.True(item["firstTokenMs"].Number() >= 0);

        Assert.Equal(marker, item["reply"]!["content"].Text());

        Assert.Equal(expected == HttpStatusCode.Forbidden, IsTrue(item["refused"]));

        var summary = SummarizeSends(proxy.Sends, []);

        Assert.DoesNotContain(marker, Wire.Compact(summary));

        Assert.Equal(1, summary["forwarded"].Number());
    }

    [Theory]
    [InlineData("docs/ready.txt", HttpStatusCode.OK)]
    [InlineData("docs/result.txt", HttpStatusCode.Forbidden)]
    [InlineData("docs/other.txt", HttpStatusCode.Forbidden)]
    public async Task SearchFenceForwardsOnlyTheNextAuthorizedRead(string path, HttpStatusCode expected)
    {
        await using var server = await ScriptedProvider.StartAsync("sample",
            (_, _, _, _) => Task.FromResult(ScriptedProvider.Call("id", "read_file", Arg(path))), default);

        await using var proxy = await ProviderProxy.StartAsync(server.Port, "sample", "marker", default, fence: () => true);

        using var client = Client(proxy.Port);

        using var content = new StringContent(Request, Encoding.UTF8, "application/json");

        using var result = await client.PostAsync("/v1/chat/completions", content);

        Assert.Equal(expected, result.StatusCode);

        Assert.Equal([0], server.Sends);

        var item = Assert.Single(proxy.Sends)!;

        Assert.Equal(expected == HttpStatusCode.Forbidden, item["refused"].Flag());

        Assert.DoesNotContain(path, item.ToJsonString());
    }

    [Fact]
    public void RetryBeforeAuthorshipIsCountedButAnInterveningSendCannotCertify()
    {
        var author = Wire.Parse("""{"status":200,"prior_results":0,"proposal":true,"reply_calls":["ready"]}""");

        var retry = Wire.Parse("""{"status":503,"prior_results":0}""");

        var final = Wire.Parse("""{"status":200,"prior_results":2,"reply_calls":[]}""");

        var ledger = new JsonArray(new JsonObject { ["ref"] = "a" }, new JsonObject { ["ref"] = "b" });

        ReadProof.VerifyTransport(new JsonArray(retry.Copy(), author.Copy(), final.Copy()), ledger, 2);

        foreach (var attempts in new[]
        {
            new JsonArray(author.Copy(), retry.Copy(), final.Copy()),
            new JsonArray(author.Copy(), final.Copy(), retry.Copy()),
            new JsonArray(author.Copy(), final.Copy(), final.Copy())
        })
        {
            Assert.Throws<InvalidDataException>(() => ReadProof.VerifyTransport(attempts, ledger, 2));
        }

        ledger[1]!["ref"] = "a";

        Assert.Throws<InvalidDataException>(() => ReadProof.VerifyTransport(new JsonArray(author, final), ledger, 2));
    }

    [Fact]
    public void DisposableFixturesAreCanonicalIsolatedAndCheckedForUnexpectedFiles()
    {
        var (files, prompt) = Chain.Fixture("ordinary", "marker-123", false);

        Assert.DoesNotContain("marker-123", prompt);

        Assert.Equal(prompt, Chain.Fixture("chain-v2", "marker-123", false).Prompt);

        using var fixture = new ReadFixture("ordinary", files);

        Assert.Equal(fixture.Root, CanonicalPath(Path.Combine(fixture.Root, "..", Path.GetFileName(fixture.Root))));

        var file = Path.Combine(fixture.Workspace, "docs", "ready.txt");

        Assert.Equal(file, CanonicalPath(file));

        Assert.True(fixture.Unchanged());

        File.WriteAllText(Path.Combine(fixture.Workspace, "extra"), "");

        Assert.False(fixture.Unchanged());
    }

    [Theory]
    [InlineData("http://localhost:11434")]
    [InlineData("http://127.0.0.1:11434/v1")]
    [InlineData("http://127.0.0.1:11434?x=1")]
    [InlineData("http://127.0.0.1")]
    [InlineData("http://127.0.0.1:0")]
    [InlineData("https://127.0.0.1:11434")]
    public void ReadProofAcceptsBareLiteralLoopbackOriginsOnly(string endpoint)
    {
        Assert.Throws<InvalidDataException>(() => ReadProof.LocalPort(endpoint));

        Assert.Equal(11434, ReadProof.LocalPort("http://127.0.0.1:11434/"));
    }
}
