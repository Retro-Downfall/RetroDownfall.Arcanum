using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Storage.Entities;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Weave;
using RetroDownfall.Arcanum.Tests.Fixtures;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class WizardIntelligenceProviderTests
{
    [Fact]
    public async Task ContextCompression_AccountsOnlyForAcceptedCurrentAttachments()
    {
        Guid sessionId = Guid.NewGuid();

        DateTimeOffset coveredAt = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

        const string summary = "A concise description of the older work.";

        Session session = new()
        {
            Id = sessionId,
            Summary = summary,
            LastSummarizedMessageAt = coveredAt.UtcDateTime,
            Entries =
            [
                new Entry { Role = MessageRole.User, Content = new string('x', 9_000), CreatedAt = coveredAt, Sequence = 1 },
                new Entry { Role = MessageRole.Assistant, Content = new string('y', 6_000), CreatedAt = coveredAt.AddMinutes(1), Sequence = 2 },
            ],
        };

        const string attachmentMarker = "Unique attachment evidence.";

        string attachmentText = attachmentMarker + new string('z', 18_000);

        SessionAttachmentRecord persisted = new(Guid.NewGuid(), sessionId, null, null,
            SessionAttachmentState.Bound, "notes", "notes.txt", 1, "noop/notes.txt", "attachment-hash",
            "text/plain", attachmentText.Length, SessionAttachmentKind.Text, coveredAt.AddMinutes(2));

        NoOpSessionAttachmentStore store = new(persistedRecord: persisted);

        ArcanumSettings settings = DefaultSettings();

        settings.Features.Attachments = true;

        settings.Providers = [DefaultProvider() with { ContextWindowLimit = 32_768 }];

        ScriptingChatClient chat = new();

        chat.EnqueueText("Reviewed the attachment.");

        WizardIntelligenceProvider wizard = CreateWizard(chat, settings,
            grimoire: new FakeGrimoireRepository { Session = session }, sessionAttachmentStore: store);

        Result<PromptTurnResult> result = await wizard.ExecutePromptAsync(
            BaseRequest() with
            {
                SessionId = sessionId,
                Prompt = "Review the notes.",
                AttachedFiles = [new("notes.txt", attachmentText), new("docs/notes.txt", attachmentText)],
                SkipSpellRouting = true,
                DisableAllTools = true,
            },
            InvocationContexts.AttendedGlobalOnlySession(), CancellationToken.None);

        Assert.Equal(2, store.PersistNewCallCount);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : null);

        string system = Assert.Single(chat.LastBufferedMessages, static message => message.Role == ChatRole.System).Text;

        Assert.Contains(summary, system, StringComparison.Ordinal);

        Assert.Contains(attachmentMarker, system, StringComparison.Ordinal);

        Assert.Equal(system.IndexOf(attachmentMarker, StringComparison.Ordinal), system.LastIndexOf(attachmentMarker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ContextPreview_CompressedSessionSummary_IsCountedAsSessionRollup()
    {
        Guid sessionId = Guid.NewGuid();

        FakeGrimoireRepository grimoire = new() { Session = BuildHeavySession(sessionId) };

        ArcanumSettings settings = DefaultSettings();

        settings.Features.CampaignRollups = true;

        settings.Providers = [DefaultProvider() with { ContextWindowLimit = 32_768 }];

        ScriptingChatClient chat = new();

        WizardIntelligenceProvider wizard = CreateWizard(chat, settings, grimoire);

        Result<ContextPreviewResult> preview = await wizard.PreviewContextAsync(
            new ContextPreviewRequest(Prompt: "Continue", Model: ModelName, SessionId: sessionId,
                NoRetrieval: true, ShowContent: true, DisableAllTools: true),
            InvocationContexts.AttendedSession(CanonicalCampaignContext.GlobalOnly), CancellationToken.None);

        Assert.True(preview.IsSuccess, preview.IsFailure ? preview.Error.Message : null);

        Assert.True(preview.Value.Compression.Applied);

        Assert.Contains("rolled-up campaign memory", preview.Value.Content?.SystemPrompt, StringComparison.Ordinal);

        ContextPreviewSource summary = Assert.Single(preview.Value.Sources, static source => source.Source is ContextTokenSource.SessionRollup);

        Assert.True(summary.Included);

        Assert.True(summary.TokenCount > 0);

        Assert.Equal(0, chat.BufferedCallCount + chat.StreamingCallCount);
    }

    /// <summary>
    /// The context preview publishes no turn accounting, so the embeddings the semantic Spell router
    /// makes each take <see cref="WeaveService"/>'s own-run branch: a run row on the <c>embedding</c>
    /// surface and one <c>Embedding</c> ledger row per provider batch. Only the model-backed auxiliary
    /// calls have nothing to record into, and no model call is made here at all.
    /// </summary>
    [Fact]
    public async Task ContextPreview_SemanticRoutingEmbeddings_EachOpenTheirOwnLedgeredEmbeddingRun()
    {
        await CreateSpellWithDeclaredToolsAsync("preview-routed", []);

        PreviewLedgerWriter writer = new();

        ServiceCollection services = new();

        services.AddSingleton<ITurnRunWriter>(writer);

        ArcanumSettings settings = DefaultSettings() with
        {
            Features = DefaultSettings().Features with
            {
                Embeddings = true,
                SemanticSpellRouting = true,
            },
            Integrations = new IntegrationSettings
            {
                Embeddings = new EmbeddingIntegrationSettings
                {
                    Provider = "local",
                    Model = "nomic-embed-text",
                },
            },
        };

        WeaveService weave = new(
            new PreviewEmbeddingGeneratorFactory(),
            new TestOptionsMonitor<ArcanumSettings>(settings),
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WeaveService>.Instance);

        ScriptingChatClient chat = new();

        WizardIntelligenceProvider wizard = CreateWizard(chat, settings, weaveService: weave);

        Result<ContextPreviewResult> preview = await wizard.PreviewContextAsync(
            new ContextPreviewRequest(
                Prompt: "inspect semantic routing",
                Model: ModelName,
                WorkingDirectory: _workspace.Root),
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        Assert.True(preview.IsSuccess);

        Assert.Equal("preview-routed", preview.Value.SelectedSpell);

        // Pure embedding mode resolves the Spell by vector similarity: no model call of any kind.
        Assert.Equal(0, chat.BufferedCallCount);

        Assert.Contains(preview.Value.AuxiliaryCalls, static call => call.Purpose == "spell-catalog-embedding");

        Assert.Contains(preview.Value.AuxiliaryCalls, static call => call.Purpose == "spell-routing-embedding");

        // The catalog embedding and the prompt embedding are separate WeaveService calls, so two runs.
        Assert.Equal(2, writer.Runs.Count);

        Assert.All(writer.Runs, static run => Assert.Equal("embedding", run.Surface));

        Assert.Equal(2, writer.Operations.Count);

        Assert.All(writer.Operations, static operation => Assert.Equal(BillableOperationType.Embedding, operation.OperationType));

        Assert.Equal(writer.Runs.Count, writer.Completions.Count);
    }

    /// <summary>
    /// The other half of the preview's billing boundary (DESIGN, billable boundary): the model-backed
    /// routing call is invoked and reported in <c>auxiliaryCalls</c>, but the preview publishes no turn
    /// accounting, so it has no handle to record into and writes no run and no ledger row. A run or a row
    /// appearing here would mean the documented boundary had moved.
    /// </summary>
    [Fact]
    public async Task ContextPreview_ModelBackedRoutingCall_IsReportedButWritesNoRunOrLedgerRow()
    {
        await CreateSpellWithDeclaredToolsAsync("preview-llm-routed", []);

        PreviewLedgerWriter writer = new();

        ScriptingChatClient chat = new()
        {
            UsageTotalTokens = 30,
        };

        chat.EnqueueText("""{"spellName":"preview-llm-routed","entities":[]}""");

        WizardIntelligenceProvider wizard = CreateWizard(chat, turnRunWriter: writer);

        Result<ContextPreviewResult> preview = await wizard.PreviewContextAsync(
            new ContextPreviewRequest(
                Prompt: "inspect model routing",
                Model: ModelName,
                WorkingDirectory: _workspace.Root),
            InvocationContexts.AttendedSession(),
            CancellationToken.None);

        Assert.True(preview.IsSuccess);

        Assert.Equal(1, chat.BufferedCallCount);

        ContextPreviewAuxiliaryCall routing = Assert.Single(
            preview.Value.AuxiliaryCalls,
            static call => call.Purpose == "routing");

        Assert.Equal(TokenEstimateClassification.ProviderReported, routing.Classification);

        Assert.Empty(writer.Runs);

        Assert.Empty(writer.Operations);
    }

    private sealed class PreviewLedgerWriter : ITurnRunWriter
    {
        public List<InferenceRunStart> Runs { get; } = [];

        public List<InferenceRunStatus> Completions { get; } = [];

        public List<BillableOperationRecord> Operations { get; } = [];

        public Task<Guid> StartRunAsync(
            InferenceRunStart start,
            CancellationToken cancellationToken = default)
        {
            lock (Runs)
            {
                Runs.Add(start);
            }

            return Task.FromResult(Guid.NewGuid());
        }

        public Task CompleteRunAsync(
            Guid runId,
            InferenceRunStatus status,
            CancellationToken cancellationToken = default)
        {
            lock (Runs)
            {
                Completions.Add(status);
            }

            return Task.CompletedTask;
        }

        public Task<bool> TryAbandonRunAsync(Guid runId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<Guid> RecordBillableOperationAsync(
            BillableOperationRecord operation,
            CancellationToken cancellationToken = default)
        {
            lock (Runs)
            {
                Operations.Add(operation);
            }

            return Task.FromResult(Guid.NewGuid());
        }
    }

    private sealed class PreviewEmbeddingGeneratorFactory : IEmbeddingGeneratorFactory
    {
        public Task<EmbeddingGeneratorLease> ResolveGeneratorAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new EmbeddingGeneratorLease(new PreviewEmbeddingGenerator(), ownsGenerator: true));
    }

    private sealed class PreviewEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            GeneratedEmbeddings<Embedding<float>> result = [];

            foreach (string _ in values)
            {
                result.Add(new Embedding<float>(new float[] { 1f, 0f, 0f }));
            }

            return Task.FromResult(result);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
