using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class WizardIntelligenceProviderTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Provider_call_progress_reports_each_round_without_revealing_hidden_reasoning_or_inventing_usage(
        bool reportFinalUsage)
    {
        const string privateReasoning = "provider-activity-private-reasoning-canary";

        ScriptingChatClient chat = new();

        FunctionCallContent call = new("provider-activity-tool", "get_local_system_time", new Dictionary<string, object?>());

        chat.EnqueueStreamUpdates(
            new ChatResponseUpdate(ChatRole.Assistant, [call]),
            new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails
            {
                InputTokenCount = 130,
                OutputTokenCount = 11,
                TotalTokenCount = 141,
                CachedInputTokenCount = 95,
            })]) { FinishReason = ChatFinishReason.ToolCalls });

        ChatResponseUpdate reasoning = new(ChatRole.Assistant, [new TextReasoningContent(privateReasoning)]);

        ChatResponseUpdate final = new() { FinishReason = ChatFinishReason.Length };
        if (reportFinalUsage)
        {
            final.Contents.Add(new UsageContent(new UsageDetails
            {
                InputTokenCount = 227,
                OutputTokenCount = 19,
                TotalTokenCount = 246,
                CachedInputTokenCount = 201,
                ReasoningTokenCount = 15,
            }));
        }

        chat.EnqueueStreamUpdates(reasoning, final);

        OutputLimitObservation observed = await ObserveOutputLimitTurnAsync(
            CreateWizard(chat, SettingsWithReasoning()), true,
            OutputLimitRequest() with { DisableAllTools = false, DisableMcpTools = true });

        Assert.True(observed.Success, observed.WireJson);

        Assert.Equal("length", observed.FinishReason);

        Assert.Equal(2, chat.StreamingCallCount);

        Assert.Single(observed.ToolCalls);

        Assert.DoesNotContain(privateReasoning, observed.WireJson, StringComparison.Ordinal);

        Assert.DoesNotContain(observed.Events, static frame => frame.Type == IntelligenceEventType.Reasoning);

        JsonElement[] frames = observed.Events
            .Select(static frame => JsonSerializer.SerializeToElement(frame, ArcanumJsonContext.Default.IntelligenceEvent))
            .ToArray();

        JsonElement[] progress = frames
            .Where(static frame => frame.GetProperty("type").GetString() == "providerCall")
            .Select(static frame => frame.GetProperty("providerCall"))
            .ToArray();

        JsonElement[] completions = progress
            .Where(static update => update.GetProperty("phase").GetString() == "completed")
            .ToArray();

        Assert.Equal(2, completions.Length);

        JsonElement first = completions[0];

        JsonElement last = completions[1];

        string? firstId = first.GetProperty("modelCallId").GetString();

        string? lastId = last.GetProperty("modelCallId").GetString();

        Assert.False(string.IsNullOrEmpty(firstId));

        Assert.False(string.IsNullOrEmpty(lastId));

        Assert.NotEqual(firstId, lastId);

        Assert.Equal(["started", "active", "completed"], progress
            .Where(update => update.GetProperty("modelCallId").GetString() == lastId)
            .Select(static update => update.GetProperty("phase").GetString()));

        Assert.False(first.GetProperty("usage").TryGetProperty("reasoningTokens", out _));

        Assert.Equal("tool_calls", first.GetProperty("finishReason").GetString());

        Assert.Equal("length", last.GetProperty("finishReason").GetString());

        Assert.Equal(130, first.GetProperty("usage").GetProperty("inputTokens").GetInt64());

        Assert.Equal(11, first.GetProperty("usage").GetProperty("outputTokens").GetInt64());

        Assert.Equal(95, first.GetProperty("usage").GetProperty("cachedInputTokens").GetInt64());

        if (reportFinalUsage)
        {
            JsonElement usage = last.GetProperty("usage");

            Assert.Equal(227, usage.GetProperty("inputTokens").GetInt64());

            Assert.Equal(19, usage.GetProperty("outputTokens").GetInt64());

            Assert.Equal(201, usage.GetProperty("cachedInputTokens").GetInt64());

            Assert.Equal(15, usage.GetProperty("reasoningTokens").GetInt64());
        }
        else
        {
            Assert.False(last.TryGetProperty("usage", out _));
        }

        Assert.Equal(reportFinalUsage ? 30 : 11, observed.Usage?.CompletionTokens);

        JsonElement active = Assert.Single(progress, update =>
            update.GetProperty("modelCallId").GetString() == lastId
            && update.GetProperty("phase").GetString() == "active");

        Assert.False(active.TryGetProperty("usage", out _));

        Assert.InRange(last.GetProperty("firstActivityMilliseconds").GetInt64(), 0,
            last.GetProperty("elapsedMilliseconds").GetInt64());

        int firstCompletionIndex = Array.FindIndex(frames, frame =>
            frame.TryGetProperty("providerCall", out JsonElement update)
            && update.GetProperty("modelCallId").GetString() == firstId
            && update.GetProperty("phase").GetString() == "completed");

        Assert.InRange(firstCompletionIndex, 0,
            Array.FindIndex(frames, static frame => frame.GetProperty("type").GetString() == "toolCall") - 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_call_progress_observes_actual_Ollama_reasoning_on_a_tool_free_stream(bool hasReasoning)
    {
        const string privateReasoning = "synthetic-ollama-private-activity";

        ArcanumSettings settings = DefaultSettings() with
        {
            Providers = [DefaultProvider() with
            {
                Endpoint = "http://127.0.0.1:11434/v1",
                LocalRuntimeId = "test-ollama",
            }],
            LocalRuntimes = [new() { Id = "test-ollama", Adapter = "ollama", ManagementEndpoint = "http://127.0.0.1:11434" }],
        };

        string delta = hasReasoning
            ? """{"role":"assistant","reasoning":"synthetic-ollama-private-activity"}"""
            : """{"role":"assistant"}""";

        using SyntheticOutputHttpFactory http = new(true, SyntheticSse(delta, "length"));

        TestOptionsMonitor<ArcanumSettings> monitor = new(settings);

        ChatClientFactory factory = new(http, monitor, new OutputLimitCredentialResolver());

        ModelTokenEstimator estimator = new(new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance));

        WizardIntelligenceProvider wizard = CreateWizard(new(), settings, factory: factory,
            modelTokenEstimator: estimator, executor: new ModelCallExecutor(estimator, monitor));

        OutputLimitObservation observed = await ObserveOutputLimitTurnAsync(wizard, true, OutputLimitRequest() with { Reasoning = null });

        Assert.True(observed.Success, observed.WireJson);

        Assert.Empty(observed.ToolCalls);

        Assert.DoesNotContain(privateReasoning, observed.WireJson, StringComparison.Ordinal);

        Assert.DoesNotContain(observed.Events, static frame => frame.Type is IntelligenceEventType.Token or IntelligenceEventType.Reasoning);

        ProviderCallProgress[] progress = observed.Events
            .Where(static frame => frame.ProviderCall is not null)
            .Select(static frame => frame.ProviderCall!)
            .ToArray();

        ProviderCallPhase[] expectedPhases = hasReasoning
            ? [ProviderCallPhase.Started, ProviderCallPhase.Active, ProviderCallPhase.Completed]
            : [ProviderCallPhase.Started, ProviderCallPhase.Completed];

        Assert.Equal(expectedPhases, progress.Select(static update => update.Phase));

        Assert.All(progress, update => Assert.Equal(progress[0].ModelCallId, update.ModelCallId));

        Assert.Equal(hasReasoning, progress[^1].FirstActivityMilliseconds.HasValue);

        Assert.Equal("length", progress[^1].FinishReason);

        Assert.Equal(8, progress[^1].Usage?.OutputTokens);

        Assert.Equal(1, http.Sends);
    }
}
