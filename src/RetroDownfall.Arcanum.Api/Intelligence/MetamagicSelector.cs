using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Api.Intelligence;

internal sealed record MetamagicSelectorResult(string Outcome, string? Id, int Sends,
    long? InputTokens, long? OutputTokens, long ElapsedMilliseconds, long? CostBound)
{
    internal Func<bool>? Current { get; init; }

    internal UsageDetails? Usage { get; init; }

    internal string? Model { get; init; }

    internal string? ModelCallId { get; init; }
}

internal static class MetamagicSelector
{
    private const int OutputTokens = 32;

    private const int FramingTokens = 256;

    internal static async Task<MetamagicSelectorResult> SelectAsync(IModelCallExecutor executor,
        IChatClientFactory factory, ArcanumSettings settings, ChatClientLease actor,
        int firstLines, int secondLines, int? displacedTokens, int? fallbackTokens, CancellationToken ct,
        (int First, int Second)? discoveryHits = null)
    {
        long start = Stopwatch.GetTimestamp();

        Admission? admission = null;

        UsageDetails? usage = null;

        string? resolved = null;

        Func<bool>? current = null;

        using var observation = new ModelCallExecutor.FailureObservation();

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);

        deadline.CancelAfter(TimeSpan.FromSeconds(10));

        MetamagicSelectorResult Finish(string outcome, string? id = null)
        {
            if (InferenceWorkAttempt.IsCancellationRequested(ct)) outcome = "cancelled";
            else if (deadline.IsCancellationRequested) outcome = "timeout";

            return new(outcome, outcome == "selected" ? id : null, admission?.Sends ?? 0,
                usage?.InputTokenCount, usage?.OutputTokenCount, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                admission?.CostBound)
            {
                Current = outcome == "selected" ? current : null,
                Usage = usage,
                Model = resolved,
                ModelCallId = observation.ModelCallId.Length == 0 ? null : observation.ModelCallId,
            };
        }

        try
        {
            InferenceWorkAttempt.ThrowIfDispatchCancelled(ct);

            if (firstLines is < 1 or > MetamagicPlan.MaxReadLines || secondLines is < 1 or > MetamagicPlan.MaxReadLines)
                return Finish("invalid");

            if (firstLines == secondLines) return Finish("tie");

            if (displacedTokens is not > 0 || fallbackTokens is not > 0) return Finish("missingEstimate");

            if (executor is not ModelCallExecutor native || factory is not ChatClientFactory || !actor.UsesOpenAiChatAdapter
                || ResolveFast(settings, actor.Provider) is not { } model) return Finish("unavailable");

            using ChatClientLease fast = await factory.ResolveClientAsync(model, deadline.Token).ConfigureAwait(false);

            if (!fast.UsesOpenAiChatAdapter || fast.ResolvedModel != model || !SameRoute(actor.Provider, fast.Provider)
                || ProviderWorkClientIdentity.Lookup(fast.ChatClient) is not { Ollama: true } identity)
                return Finish("stale");

            // The selector owns a fresh lease. Its gate never attaches to the actor's client.
            resolved = fast.ResolvedModel;

            admission = new(fast.Provider, model, displacedTokens.Value, fallbackTokens.Value);

            identity.DispatchPolicy.Selector = admission;

            string prompt = discoveryHits is { } hits
                ? MetamagicManifest.RankingInstruction + FormattableString.Invariant($" a: {firstLines} lines, {hits.First} hits. b: {secondLines} lines, {hits.Second} hits.")
                : FormattableString.Invariant(
                $$"""Metamagic selector. Two independent reads are eligible. Choose the shorter read first. a: {{firstLines}} lines. b: {{secondLines}} lines. Return only JSON {"id":"a"}, {"id":"b"} or {"id":"abstain"}.""");

            ChatOptions options = new()
            {
                Temperature = 0,
                MaxOutputTokens = OutputTokens,
                ResponseFormat = ChatResponseFormat.Json,
                Reasoning = new() { Effort = ReasoningEffort.None },
            };

            var call = await native.ExecuteObservedBufferedAsync(fast.ChatClient, [new(ChatRole.User, prompt)], options,
                UnrestrictedTurnBudget.Instance, ModelCallPurpose.MetamagicSelection, deadline.Token,
                new(fast.Provider, model, OutputTokens, 0), observation, null).ConfigureAwait(false);

            if (call.IsFailure || admission.Sends != 1) return Finish(admission.Refusal ?? "unavailable");

            usage = call.Value.Usage;

            current = identity.DispatchPolicy.SelectorCurrent;

            if (!current()) return Finish("stale");

            ChatResponse response = call.Value.Response;

            if (response.FinishReason != ChatFinishReason.Stop || response.ModelId != model
                || response.Messages is not [{ Role: var role, Contents: [TextContent { Text: { Length: <= 128 } answer }] }]
                || role != ChatRole.Assistant || usage?.OutputTokenCount is > OutputTokens)
                return Finish("invalid");

            return Parse(answer) switch
            {
                "abstain" => Finish("declined"),
                "a" => Finish("selected", "a"),
                "b" => Finish("selected", "b"),
                _ => Finish("invalid"),
            };
        }
        catch (Exception)
        {
            // Cancellation and timeout still charge a request that entered transport.
            // Never propagate an untrusted provider payload into selector diagnostics.
            return Finish(admission?.Refusal ?? "unavailable");
        }
    }

    private static string? Parse(string answer)
    {
        try
        {
            using JsonDocument json = JsonDocument.Parse(answer, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 1 });

            var root = json.RootElement;

            return root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1
                && root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool SameRoute(ProviderSettings actor, ProviderSettings fast) =>
        actor.Type == AiProviderKind.OpenAICompatible && actor.Type == fast.Type && fast.Name == actor.Name
        && fast.Endpoint == actor.Endpoint && fast.LocalRuntimeId == actor.LocalRuntimeId
        && fast.ContextWindowLimit == actor.ContextWindowLimit;

    private static string? ResolveFast(ArcanumSettings? settings, ProviderSettings actor)
    {
        if (string.IsNullOrWhiteSpace(settings?.FastModel)
            || !ProviderResolver.TryResolveProviderForModel(settings, settings.FastModel, out var provider, out var model)
            || provider is null || !SameRoute(actor, provider) || provider.LocalRuntimeId is not { Length: > 0 } id
            || !Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttp || endpoint.AbsolutePath.TrimEnd('/') != "/v1"
            || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0
            || !IPAddress.TryParse(endpoint.IdnHost, out var ip) || !IPAddress.IsLoopback(ip)) return null;

        var runtimes = settings.LocalRuntimes.Where(runtime => runtime.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();

        return runtimes is [{ Adapter: LocalRuntimeAdapterCatalog.Ollama } runtime]
            && LocalRuntimeAdapterCatalog.TryGetManagementUri(runtime, out var management)
            && management!.AbsolutePath == "/" && management.GetLeftPart(UriPartial.Authority) == endpoint.GetLeftPart(UriPartial.Authority)
            ? model : null;
    }

    internal sealed class Admission(ProviderSettings provider, string model, int displacedTokens, int fallbackTokens)
    {
        internal int Sends { get; private set; }

        internal long? CostBound { get; private set; }

        internal string? Refusal { get; private set; }

        internal bool Current(ArcanumSettings? settings) => ResolveFast(settings, provider) == model;

        internal bool Admit(PipelineMessage message, ArcanumSettings? settings)
        {
            Refusal = "stale";

            if (Sends != 0 || !Current(settings) || message.Request.Content is not { } content) return false;

            // Price the final serialized SDK body at one token per UTF-8 byte plus
            // framing and the emitted answer cap. This fixed JSON-object route does
            // not trigger the schema augmentation handler's compatibility retry.
            using MemoryStream body = new();

            content.WriteTo(body, message.CancellationToken);

            long requestBound = body.Length + FramingTokens + OutputTokens;

            CostBound = requestBound + fallbackTokens;

            if (requestBound > ArcanumSettingClamps.ContextWindowLimit(provider.ContextWindowLimit))
            {
                Refusal = "contextLimit";

                return false;
            }

            Refusal = CostBound < displacedTokens ? null : "uneconomic";

            return Refusal is null;
        }

        internal void Sent() => Sends++;
    }
}
