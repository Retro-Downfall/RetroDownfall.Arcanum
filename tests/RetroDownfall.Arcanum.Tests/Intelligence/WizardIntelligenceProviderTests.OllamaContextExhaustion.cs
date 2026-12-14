using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class WizardIntelligenceProviderTests
{
    [Theory]
    [InlineData(true, true, null, 4096, 8192, false, 5)]
    [InlineData(false, true, null, 4096, 8192, false, 5)]
    [InlineData(true, true, 8, 8, 8192, false, 3)]
    [InlineData(true, false, null, 4096, 8192, false, 3)]
    [InlineData(true, true, null, 4095, 8191, false, 3)]
    [InlineData(true, true, null, 4095, 8192, false, 3)]
    [InlineData(true, true, null, 4096, 8192, true, 5)]
    [InlineData(true, true, null, 4078, 8174, true, 3)]
    public async Task Ollama_context_exhaustion_distinguishes_a_full_window_from_an_output_limit(
        bool streaming, bool ollama, int? outputLimit, int outputTokens, int usageTotal, bool earlierToolCall, int expectedNotice)
    {
        ArcanumSettings settings = DefaultSettings() with
        {
            Providers = [DefaultProvider() with
            {
                Endpoint = "http://127.0.0.1:11434/v1",
                LocalRuntimeId = ollama ? "test-ollama" : null,
                ContextWindowLimit = 8192,
            }],
            LocalRuntimes = [new() { Id = "test-ollama", Adapter = "ollama", ManagementEndpoint = "http://127.0.0.1:11434" }],
        };

        int inputTokens = outputLimit is null ? 4096 : usageTotal - outputTokens;

        string usage = FormattableString.Invariant($$"""{"prompt_tokens":{{inputTokens}},"completion_tokens":{{outputTokens}},"total_tokens":{{usageTotal}}}""");

        string body = streaming
            ? SyntheticSse("""{"role":"assistant"}""", "length").Replace(
                """{"prompt_tokens":10,"completion_tokens":8,"total_tokens":18}""", usage, StringComparison.Ordinal)
            : $$"""{"id":"context-full","object":"chat.completion","created":1,"model":"wizard-test-model","choices":[{"index":0,"message":{"role":"assistant","content":""},"finish_reason":"length"}],"usage":{{usage}}}""";

        string[] responses = earlierToolCall ? [SyntheticToolSse("{}", "tool_calls"), body] : [body];

        using SyntheticOutputHttpFactory http = new(streaming, responses);

        TestOptionsMonitor<ArcanumSettings> monitor = new(settings);

        ChatClientFactory factory = new(http, monitor, new OutputLimitCredentialResolver());

        ModelTokenEstimator estimator = new(new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance));

        WizardIntelligenceProvider wizard = CreateWizard(new(), settings, factory: factory,
            modelTokenEstimator: estimator, executor: new ModelCallExecutor(estimator, monitor));

        OutputLimitObservation observed = await ObserveOutputLimitTurnAsync(wizard, streaming,
            OutputLimitRequest() with
            {
                MaxOutputTokens = outputLimit,
                Reasoning = null,
                DisableAllTools = !earlierToolCall,
                DisableMcpTools = true,
            });

        Assert.True(observed.Success, observed.WireJson);

        Assert.Equal("length", observed.FinishReason);

        Assert.Equal(string.Empty, observed.Text);

        Assert.Equal(usageTotal + (earlierToolCall ? 18 : 0), observed.Usage?.TotalTokens);

        InferenceNotice notice = Assert.Single(observed.Notices);

        Assert.Equal(expectedNotice, (int)notice.Code);

        if (expectedNotice == 5)
        {
            Assert.Contains("same Session", notice.Message, StringComparison.Ordinal);
        }

        Assert.Equal(earlierToolCall ? 2 : 1, http.Sends);
    }
}
