using Microsoft.Extensions.AI;

using Microsoft.Extensions.Logging.Abstractions;

using RetroDownfall.Arcanum.Api.Intelligence;

using RetroDownfall.Arcanum.Core.Configuration;

using RetroDownfall.Arcanum.Core.Intelligence;

using RetroDownfall.Arcanum.Core.Intelligence.Models;

using RetroDownfall.Arcanum.Core.Primitives;

using RetroDownfall.Arcanum.Core.Storage;

using RetroDownfall.Arcanum.Core.Storage.Entities;

using RetroDownfall.Arcanum.Tests.Support;

using MeAiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class InferenceContextBuilderTests
{
    [Fact]
    public void HasStatelessMessages_WhenMessagesPresent_ReturnsTrue()
    {
        PingRequest request = new(
            Prompt: "x",
            Model: "m",
            WorkingDirectory: string.Empty,
            StatelessMessages: [new CoreChatMessage("user", "hi")]);

        Assert.True(InferenceContextBuilder.HasStatelessMessages(request));
    }

    [Fact]
    public void MapGrimoireToMeAiMessages_StripsTrailingEmptyAssistant()
    {
        Session session = new()
        {
            Id = Guid.NewGuid(),

            Entries =
            [
                new Entry { Role = MessageRole.User, Content = "q", CreatedAt = DateTimeOffset.UtcNow },

                new Entry { Role = MessageRole.Assistant, Content = string.Empty, CreatedAt = DateTimeOffset.UtcNow.AddSeconds(1) },
            ],
        };

        List<MeAiChatMessage> messages = InferenceContextBuilder.MapGrimoireToMeAiMessages(session, "next");

        Assert.Equal(2, messages.Count);

        Assert.Equal(ChatRole.User, messages[0].Role);

        Assert.Equal("q", messages[0].Text);

        Assert.Equal(ChatRole.User, messages[1].Role);

        Assert.Equal("next", messages[1].Text);
    }

    [Fact]
    public void ComputeEffectiveCompressionLimit_MatchesThresholdMath()
    {
        int limit = InferenceContextBuilder.ComputeEffectiveCompressionLimit(8192, 80);

        Assert.Equal(6553, limit);
    }

    [Fact]
    public void BuildInitialMeAiChatMessages_Stateless_MapsRoles()
    {
        PingRequest request = new(
            Prompt: "ignored",
            Model: "m",
            WorkingDirectory: string.Empty,
            StatelessMessages:
            [
                new CoreChatMessage("system", "sys"),
                new CoreChatMessage("user", "hello"),
            ]);

        List<MeAiChatMessage> messages = InferenceContextBuilder.BuildInitialMeAiChatMessages(request, null, "ignored");

        Assert.Equal(2, messages.Count);

        Assert.Equal(ChatRole.System, messages[0].Role);

        Assert.Equal(ChatRole.User, messages[1].Role);
    }

    [Fact]
    public async Task LoadThreadAsync_StatelessRequest_ReturnsNull()
    {
        InferenceContextBuilder builder = CreateBuilder(new NullGrimoireRepository());

        Session? thread = await builder.LoadThreadAsync(
            new PingRequest(
                Prompt: "x",
                Model: "m",
                WorkingDirectory: string.Empty,
                StatelessMessages: [new CoreChatMessage("user", "hi")]),
            CancellationToken.None);

        Assert.Null(thread);
    }

    [Fact]
    public void TryApplyContextCompressionIfNeeded_WhenSummaryGrowsThePrompt_KeepsTheOriginalHistory()
    {
        InferenceContextBuilder builder = CreateBuilder(new NullGrimoireRepository());

        DateTimeOffset coveredAt = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

        Session thread = new()
        {
            Id = Guid.NewGuid(),
            Summary = string.Concat(Enumerable.Repeat("An extensive session summary. ", 200)),
            LastSummarizedMessageAt = coveredAt.UtcDateTime,
            Entries =
            [
                new Entry { Role = MessageRole.User, Content = "Earlier question", CreatedAt = coveredAt },
                new Entry
                {
                    Role = MessageRole.Assistant,
                    Content = new string('w', 785),
                    CreatedAt = coveredAt.AddMinutes(1),
                },
            ],
        };

        PingRequest request = new("Follow-up", SessionId: thread.Id);

        List<MeAiChatMessage> messages = InferenceContextBuilder.BuildInitialMeAiChatMessages(request, thread, request.Prompt);

        using ChatClientLease lease = CreateLease(contextWindowLimit: 1024);

        ChatOptions options = new();

        ModelTokenEstimator estimator = new(new InferenceTokenizerResolver(NullLogger<InferenceTokenizerResolver>.Instance));

        int rawTokens = estimator.EstimateContext(new ModelTokenizationRequest(lease.Provider, lease.ResolvedModel, messages, options, 0, 0)).TotalTokens;

        Assert.InRange(rawTokens, InferenceContextBuilder.ComputeEffectiveCompressionLimit(1024, 85) + 1, 1024);

        (bool compressed, List<MeAiChatMessage> selected) = builder.TryApplyContextCompressionIfNeeded(
            new ContextCompressionRequest
            {
                Request = request,
                Messages = messages,
                Thread = thread,
                NewUserPrompt = request.Prompt,
                Lease = lease,
                ChatOptions = options,
            });

        Assert.False(compressed);

        Assert.Same(messages, selected);
    }

    /// <summary>
    /// Read-time compression rebuilds the transcript from Grimoire entries, which store text only.
    /// Scrying foci are ephemeral current-turn content threaded onto the last message, so a rebuild
    /// that does not re-attach them silently sends a vision turn with no image (DESIGN §10.2.4).
    /// </summary>
    [Fact]
    public void TryApplyContextCompressionIfNeeded_WhenCompressed_ReAttachesScryingFoci()
    {
        InferenceContextBuilder builder = CreateBuilder(new NullGrimoireRepository());

        Session thread = CreateSummarizedSession();

        ScryingFocusDto focus = new(Convert.ToBase64String([1, 2, 3, 4]), "image/png");

        PingRequest request = new(
            Prompt: "what is in this image?",
            Model: "m",
            WorkingDirectory: string.Empty,
            SessionId: thread.Id,
            ScryingFoci: [focus]);

        List<MeAiChatMessage> messages = InferenceContextBuilder.BuildInitialMeAiChatMessages(
            request,
            thread,
            request.Prompt);

        Assert.Single(messages[^1].Contents.OfType<DataContent>());

        using ChatClientLease lease = CreateLease();

        (bool compressed, List<MeAiChatMessage> rebuilt) = builder.TryApplyContextCompressionIfNeeded(
            new ContextCompressionRequest
            {
                Request = request,

                Messages = messages,

                Thread = thread,

                NewUserPrompt = request.Prompt,

                Lease = lease,

                ChatOptions = new ChatOptions(),

                ScryingFoci = request.ScryingFoci,
            });

        Assert.True(compressed);

        DataContent image = Assert.Single(rebuilt[^1].Contents.OfType<DataContent>());

        Assert.Equal("image/png", image.MediaType);
    }

    private static Session CreateSummarizedSession()
    {
        DateTimeOffset start = DateTimeOffset.UtcNow.AddHours(-1);

        Session thread = new()
        {
            Id = Guid.NewGuid(),

            Summary = "The campaign so far.",

            LastSummarizedMessageAt = start.AddMinutes(30).UtcDateTime,
        };

        for (int index = 0; index < 40; index++)
        {
            thread.Entries.Add(new Entry
            {
                Role = index % 2 == 0 ? MessageRole.User : MessageRole.Assistant,

                Content = $"turn {index}: " + new string('w', 256),

                CreatedAt = start.AddMinutes(index + 1),
            });
        }

        return thread;
    }

    private static ChatClientLease CreateLease(int contextWindowLimit = 256) =>
        new(
            new NullChatClient(),
            new ProviderSettings
            {
                Name = "test",

                Type = AiProviderKind.OpenAICompatible,

                Endpoint = "http://localhost",

                ContextWindowLimit = contextWindowLimit,
            },
            "m",
            ownedHttpClient: null);

    private sealed class NullChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<MeAiChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<MeAiChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;

            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static InferenceContextBuilder CreateBuilder(IGrimoireRepository grimoire)
    {
        ArcanumSettings settings = new();

        InferenceTokenizerResolver tokenizerResolver = new(NullLogger<InferenceTokenizerResolver>.Instance);

        IContextCompressionService compression = new ContextCompressionService(
            grimoire,
            new TestOptionsSnapshot<ArcanumSettings>(settings),
            tokenizerResolver,
            NullLogger<ContextCompressionService>.Instance);

        return new InferenceContextBuilder(
            grimoire,
            new TestOptionsSnapshot<ArcanumSettings>(settings),
            NullLogger<InferenceContextBuilder>.Instance,
            compression);
    }

    private sealed class NullGrimoireRepository : IGrimoireRepository
    {
        public Task<(Guid SessionId, Guid AssistantEntryId)> BeginAssistantReplyAsync(
            Guid? sessionId,
            string prompt,
            string model,
            CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task FinalizeAssistantEntryAsync(Guid assistantEntryId, string fullContent, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task DiscardAssistantEntryAsync(Guid assistantEntryId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task AppendToolInteractionAsync(
            Guid sessionId,
            string toolName,
            string arguments,
            string result,
            string modelUsed,
            CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task SaveCompletedExchangeAsync(string userPrompt, string assistantText, string modelUsed, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<List<GrimoireEntryDto>?> GetSessionEntriesAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<List<GrimoireEntryDto>?> GetRecentSessionEntriesAsync(Guid sessionId, int takeLast, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<GrimoireEntryDto?> GetEntryByIdAsync(Guid sessionId, Guid entryId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<bool> DeleteEntryAsync(Guid sessionId, Guid entryId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<bool> SetEntryPinnedAsync(Guid sessionId, Guid entryId, bool pinned, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<int> GetPinnedEntryCountAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<List<Guid>> GetSessionsNeedingSummarizationAsync(int threshold, DateTime idleCutoff, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<List<Entry>> GetUnsummarizedEntriesAsync(Guid sessionId, DateTime watermark, int batchSize, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<bool> SessionExistsAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task IncrementSessionTokensAsync(Guid sessionId, long totalTokens, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task IncrementSessionTokensAndCostAsync(Guid sessionId, long totalTokens, decimal costUsd, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<decimal> GetTodaySpendAsync(CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task AdvanceCampaignLogWatermarkAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task UpdateSessionCampaignRollupAsync(Guid sessionId, string summary, DateTime lastSummarizedMessageAt, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<string?> ReadLoreAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<LoreDto> ScribeLoreAsync(string key, string value, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<bool> DeleteLoreAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<ListPageResult<LoreDto>> ListLoreAsync(int? limit = null, int offset = 0, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<LoreDto?> GetLoreAsync(string key, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<Result<string>> SearchArchivesAsync(string query, int maxResults, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task RecordWorkspaceContextAsync(WorkspaceContext context, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<WorkspaceContext?> GetLatestWorkspaceContextAsync(string workspacePath, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<Session?> GetSessionAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<Session?>(null);

        public Task<Session?> GetSessionHeaderAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult<Session?>(null);
    }
}
