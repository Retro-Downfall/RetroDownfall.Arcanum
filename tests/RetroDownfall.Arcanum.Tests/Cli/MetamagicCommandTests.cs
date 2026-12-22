using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RetroDownfall.Arcanum.Cli.Infrastructure;
using RetroDownfall.Arcanum.Core.Security;

namespace RetroDownfall.Arcanum.Tests.Cli;

[Trait("Category", "Integration")]
[Collection("GlobalConsole")]
public sealed class MetamagicCommandTests
{
    [Theory]
    [InlineData("status")]
    [InlineData("local")]
    [InlineData("ordinary")]
    [InlineData("activate")]
    [InlineData("revoke")]
    [InlineData("rollback")]
    public async Task Command_returns_typed_status_from_native_route(string verb)
    {
        using var handler = new RecordingHandler();

        const string id = "236c9c46-0be1-4567-b443-8c4efc34036e";

        string[] args = ["metamagic", verb, "--json"];

        if (verb != "status") args = [.. args, "--command-id", id, "--expected-generation", "1"];

        if (verb is "activate" or "revoke") args = [.. args, "--qualification", id];

        var result = await RunCommand(handler, args);

        Assert.Equal(0, result.ExitCode);

        using var body = JsonDocument.Parse(result.Output);

        Assert.Equal(2, body.RootElement.GetProperty("generation").GetInt64());

        Assert.Equal(verb == "status" ? "/api/metamagic" : "/api/metamagic/selection", handler.Path);

        if (verb == "status") return;

        using var command = JsonDocument.Parse(handler.Body!);

        Assert.Equal(verb, command.RootElement.GetProperty("action").GetString());

        Assert.Equal(id, command.RootElement.GetProperty("commandId").GetString());

        if (verb == "local")
        {
            Assert.Equal(1, command.RootElement.GetProperty("expectedGeneration").GetInt64());

            Assert.False(command.RootElement.TryGetProperty("qualification", out var qualification)
                && qualification.ValueKind != JsonValueKind.Null);
        }
    }

    private static Task<CliTestResult> RunCommand(RecordingHandler handler, string[] args)
    {
        ServiceCollection services = new();

        CliApplicationFactory.ConfigureCliServices(services, new ConfigurationManager());

        services.RemoveAll<IHttpClientFactory>();

        services.AddSingleton<IHttpClientFactory>(new FakeHttpClientFactory(handler));

        services.RemoveAll<ISecretStore>();

        services.AddSingleton<ISecretStore>(new FakeSecretStore());

        CliTestHarness.AddKeyedArcanumResponder(services, "test-key");

        return CliTestHarness.RunAsync(services, args);
    }

    private sealed class FakeSecretStore : ISecretStore
    {
        public Task<string?> GetApiKeyAsync() => Task.FromResult<string?>("test-key");

        public Task<SecretStoreReadResult> GetApiKeyReadResultAsync() => Task.FromResult(SecretStoreReadResult.Ok("test-key"));

        public Task SaveApiKeyAsync(string key) => Task.CompletedTask;

        public Task<string?> GetGrimoireEncryptionSecretAsync() => Task.FromResult<string?>(null);

        public Task SaveGrimoireEncryptionSecretAsync(string encryptionSecret) => Task.CompletedTask;
    }

    private sealed class FakeHttpClientFactory(RecordingHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://localhost:5001/"),
        };
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string? Path { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri!.AbsolutePath;

            if (request.Content is not null) Body = await request.Content.ReadAsStringAsync(ct);

            const string reply = """{"isSuccess":true,"data":{"generation":2,"effectiveRevision":"ordinary","previousRevision":null,"reason":"operator","contract":null,"qualifications":[]}}""";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply, System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }
}
