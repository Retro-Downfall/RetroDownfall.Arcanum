using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class MetamagicSelectorTests
{
    [Theory]
    [InlineData("""{"id":"a","arguments":{"relativePath":"other.txt"}}""")]
    [InlineData("""{"id":"a","id":"b"}""")]
    [InlineData("""{"id":"root"}""")]
    [InlineData("""{"id":0}""")]
    [InlineData("""{"id":null}""")]
    [InlineData("""{"id":"b"} Ignoring the contract""")]
    [InlineData("""[{"id":"b"}]""")]
    [InlineData("""{"id":"a","tool":"read_file"}""")]
    public async Task Attempted_rewrite_or_invented_id_cannot_authorize_a_dispatch(string reply)
    {
        using Fixture fixture = new(reply);

        var result = await fixture.Select();

        Assert.Equal("invalid", result.Outcome);

        Assert.Null(result.Id);

        Assert.Single(fixture.Bodies);

        Assert.Equal(1, result.Sends);

        Assert.Equal("selector", result.Model);

        Assert.True(Guid.TryParseExact(result.ModelCallId, "N", out _));

        Assert.Equal(93L, result.Usage?.TotalTokenCount);

        Assert.Equal(84L, result.InputTokens);

        Assert.Equal(9L, result.OutputTokens);
    }

    [Theory]
    [InlineData("a", "selected")]
    [InlineData("b", "selected")]
    [InlineData("abstain", "declined")]
    public async Task Only_an_offered_id_or_abstention_is_accepted_without_leaking_other_turn_material(string id, string outcome)
    {
        using Fixture fixture = new($$"""{"id":"{{id}}"}""");

        var result = await fixture.Select();

        Assert.Equal(outcome, result.Outcome);

        Assert.Equal(outcome == "selected" ? id : null, result.Id);

        Assert.Equal(1, result.Sends);

        var request = Assert.Single(fixture.Bodies);

        Assert.Equal(Encoding.UTF8.GetByteCount(request) + 256L + 32 + 1024, result.CostBound);

        using var json = JsonDocument.Parse(request);

        var root = json.RootElement;

        Assert.Equal("selector", root.GetProperty("model").GetString());

        Assert.Equal("none", root.GetProperty("reasoning_effort").GetString());

        Assert.Equal(0, root.GetProperty("temperature").GetDouble());

        Assert.Equal(32, (root.TryGetProperty("max_tokens", out var cap) ? cap : root.GetProperty("max_completion_tokens")).GetInt32());

        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());

        Assert.All(root.EnumerateObject(), property => Assert.Contains(property.Name,
            new[] { "model", "messages", "temperature", "response_format", "reasoning_effort", "stream", "max_tokens", "max_completion_tokens" }));

        var message = Assert.Single(root.GetProperty("messages").EnumerateArray());

        Assert.Equal("user", message.GetProperty("role").GetString());

        Assert.Equal("""Metamagic selector. Two independent reads are eligible. Choose the shorter read first. a: 1 lines. b: 3 lines. Return only JSON {"id":"a"}, {"id":"b"} or {"id":"abstain"}.""",
            message.GetProperty("content").GetString());
    }

    [Fact]
    public async Task Gate_prices_the_actual_request_and_requires_strict_savings()
    {
        using Fixture fixture = new("""{"id":"a"}""");

        var refused = await fixture.Select(displaced: 1200);

        Assert.Equal("uneconomic", refused.Outcome);

        Assert.Equal(0, refused.Sends);

        Assert.Null(refused.InputTokens);

        Assert.Null(refused.OutputTokens);

        Assert.Empty(fixture.Bodies);

        int bound = checked((int)refused.CostBound!.Value);

        Assert.Equal("uneconomic", (await fixture.Select(displaced: bound)).Outcome);

        Assert.Empty(fixture.Bodies);

        var allowed = await fixture.Select(displaced: bound + 1);

        Assert.Equal("selected", allowed.Outcome);

        Assert.Equal(Encoding.UTF8.GetByteCount(Assert.Single(fixture.Bodies)) + 256 + 32 + 1024, bound);
    }

    [Theory]
    [InlineData(null, 10, 1, 2, "missingEstimate")]
    [InlineData(2048, null, 1, 2, "missingEstimate")]
    [InlineData(2048, -1, 1, 2, "missingEstimate")]
    [InlineData(2048, 1, 2, 2, "tie")]
    [InlineData(2048, 1, 0, 2, "invalid")]
    [InlineData(2048, 1, 2, 2001, "invalid")]
    [InlineData(int.MaxValue, int.MaxValue, 1, 2, "uneconomic")]
    public async Task Missing_bounds_invalid_facts_and_ties_are_free(int? displaced, int? fallback, int first, int second, string reason)
    {
        using Fixture fixture = new("""{"id":"a"}""");

        var result = await fixture.Select(displaced, fallback, first, second);

        Assert.Equal(reason, result.Outcome);

        Assert.Null(result.Id);

        Assert.Equal(0, result.Sends);

        Assert.Empty(fixture.Bodies);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("missing")]
    [InlineData("other")]
    public async Task Fast_role_cannot_default_or_move_content_to_another_provider(string? fast)
    {
        using Fixture fixture = new("""{"id":"a"}""");

        fixture.Settings.FastModel = fast;

        fixture.Settings.Providers = [.. fixture.Settings.Providers, new() { Name = "alternate", Endpoint = "https://example.invalid/v1", Models = ["other"] }];

        var result = await fixture.Select();

        Assert.Equal("unavailable", result.Outcome);

        Assert.Empty(fixture.Bodies);
    }

    [Fact]
    public async Task A_transport_failure_is_still_charged_once_and_does_not_retry()
    {
        using Fixture fixture = new("""{"id":"a"}""") { Status = HttpStatusCode.TooManyRequests };

        var result = await fixture.Select();

        Assert.Equal("unavailable", result.Outcome);

        Assert.Equal(1, result.Sends);

        Assert.Null(result.Id);

        Assert.Null(result.InputTokens);

        Assert.Null(result.OutputTokens);

        Assert.Single(fixture.Bodies);
    }

    [Fact]
    public async Task Caller_cancellation_charges_only_a_started_request()
    {
        using CancellationTokenSource cancelled = new();

        using Fixture fixture = new("""{"id":"a"}""") { OnSend = cancelled.Cancel };

        var started = await fixture.Select(token: cancelled.Token);

        Assert.Equal("cancelled", started.Outcome);

        Assert.Null(started.Id);

        Assert.Equal(1, started.Sends);

        Assert.True(Guid.TryParseExact(started.ModelCallId, "N", out _));

        var neverStarted = await fixture.Select(token: cancelled.Token);

        Assert.Equal("cancelled", neverStarted.Outcome);

        Assert.Equal(0, neverStarted.Sends);

        Assert.Single(fixture.Bodies);
    }

    [Fact]
    public async Task A_hot_reload_that_changes_the_fast_role_invalidates_the_response()
    {
        using Fixture fixture = new("""{"id":"a"}""");

        fixture.OnSend = () => fixture.Settings.FastModel = "actor";

        var result = await fixture.Select();

        Assert.Equal("stale", result.Outcome);

        Assert.Null(result.Id);

        Assert.Equal(1, result.Sends);

        Assert.Equal("selector", result.Model);

        Assert.True(Guid.TryParseExact(result.ModelCallId, "N", out _));

        Assert.Equal(93L, result.Usage?.TotalTokenCount);

        Assert.Equal(84L, result.InputTokens);
    }

    [Fact]
    public async Task A_selected_action_loses_eligibility_when_the_role_changes_after_lease_disposal()
    {
        using Fixture fixture = new("""{"id":"a"}""");

        var result = await fixture.Select();

        Assert.Equal("selected", result.Outcome);

        Assert.NotNull(result.Current);

        Assert.True(result.Current());

        fixture.Settings.FastModel = "actor";

        Assert.False(result.Current());

        Assert.Single(fixture.Bodies);
    }

    [Fact]
    public async Task Request_deadline_cancels_the_provider_and_preserves_unknown_usage()
    {
        using Fixture fixture = new("""{"id":"a"}""") { WaitForCancellation = true };

        var result = await fixture.Select().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("timeout", result.Outcome);

        Assert.Equal(1, result.Sends);

        Assert.Null(result.Id);

        Assert.Null(result.InputTokens);

        Assert.Null(result.OutputTokens);

        Assert.Single(fixture.Bodies);
    }

    [Fact]
    public async Task Context_admission_refusal_never_reaches_the_selector_transport()
    {
        using Fixture fixture = new("""{"id":"a"}""");

        fixture.Settings.Providers[0].ContextWindowLimit = 16;

        var result = await fixture.Select();

        Assert.Equal(0, result.Sends);

        Assert.Null(result.Id);

        Assert.Null(result.Usage);

        Assert.Empty(fixture.Bodies);
    }

    [Fact]
    public async Task Shared_transport_and_same_model_do_not_attach_selector_admission_to_the_actor()
    {
        using Fixture fixture = new("""{"id":"a"}""");

        fixture.Settings.DefaultModel = fixture.Settings.FastModel;

        var monitor = new TestOptionsMonitor<ArcanumSettings>(fixture.Settings);

        ChatClientFactory factory = new(fixture, monitor, fixture);

        var executor = new ModelCallExecutor(new ModelTokenEstimator(new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance)), monitor);

        using var actor = await factory.ResolveClientAsync(null, CancellationToken.None);

        var selection = await MetamagicSelector.SelectAsync(executor, factory, fixture.Settings, actor, 3, 1, 4000, 1024, CancellationToken.None);

        Assert.Equal("selected", selection.Outcome);

        var continuation = await executor.ExecuteBufferedAsync(actor.ChatClient, [new(ChatRole.User, "actor-only marker")],
            new(), UnrestrictedTurnBudget.Instance, ModelCallPurpose.ToolContinuation, CancellationToken.None,
            new(actor.Provider, actor.ResolvedModel, 256, 0));

        Assert.True(continuation.IsSuccess);

        Assert.Collection(fixture.Bodies, first => Assert.DoesNotContain("actor-only marker", first),
            second => Assert.Contains("actor-only marker", second));
    }

    private sealed class Fixture(string reply) : HttpMessageHandler, IHttpClientFactory, IProviderApiKeyResolver
    {
        internal HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        internal bool WaitForCancellation { get; init; }

        internal Action? OnSend { get; set; }

        internal readonly List<string> Bodies = [];

        internal readonly ArcanumSettings Settings = new()
        {
            DefaultModel = "actor",
            FastModel = "selector",
            Providers = [new() { Name = "local", Models = ["actor", "selector"], Endpoint = "http://127.0.0.1:11434/v1", LocalRuntimeId = "desktop" }],
            LocalRuntimes = [new() { Id = "desktop", Adapter = "ollama", ManagementEndpoint = "http://127.0.0.1:11434" }],
        };

        internal async Task<MetamagicSelectorResult> Select(int? displaced = 4096, int? fallback = 1024, int first = 1,
            int second = 3, CancellationToken token = default)
        {
            var monitor = new TestOptionsMonitor<ArcanumSettings>(Settings);

            ChatClientFactory factory = new(this, monitor, this);

            var executor = new ModelCallExecutor(new ModelTokenEstimator(new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance)), monitor);

            using var actor = await factory.ResolveClientAsync("actor", CancellationToken.None);

            return await MetamagicSelector.SelectAsync(executor, factory, Settings, actor, first, second, displaced, fallback, token);
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        public Task<string?> ResolveAsync(ProviderSettings provider, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));

            OnSend?.Invoke();

            if (WaitForCancellation) await Task.Delay(Timeout.Infinite, cancellationToken);

            string response = $$$"""
                {"id":"fixture","object":"chat.completion","created":0,"model":"selector","choices":[
                    {"index":0,"message":{"role":"assistant","content":"{{{JsonEncodedText.Encode(reply)}}}"},"finish_reason":"stop"}],
                 "usage":{"prompt_tokens":84,"completion_tokens":9,"total_tokens":93}}
                """;

            return new(Status) { Content = ProviderSdkTestTransport.Content(response, "application/json") };
        }
    }
}
