using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class MetamagicChainTests
{
    // Keep compilation, fixture creation and inference outside the timed region.
    // A controlled adapter and local SQL row make authority traffic countable in both arms.
    [SkippableFact]
    public async Task Measure_guarded_hops_against_a_fixed_sequence()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        SqliteNativeRuntime.Instance.Initialize();

        using SqliteConnection database = new("Data Source=:memory:");

        database.Open();

        using var query = database.CreateCommand();

        query.CommandText = "CREATE TABLE authority (generation INTEGER); INSERT INTO authority VALUES (1)";

        query.ExecuteNonQuery();

        query.CommandText = "SELECT generation FROM authority";

        int reads = 0;

        Task<bool> Authorized(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            reads++;

            return Task.FromResult(query.ExecuteScalar() is 1L);
        }

        RuntimeProbe probe = new();

        LocalRuntimeInspector inspector = new([probe]);

        const string endpoint = "http://127.0.0.1:11434";

        ProviderSettings provider = new() { Name = "fixture", Endpoint = endpoint + "/v1", LocalRuntimeId = "local" };

        ArcanumSettings settings = new()
        {
            LocalRuntimes = [new() { Id = "local", Adapter = probe.AdapterId, ManagementEndpoint = endpoint }],
        };

        string leaseText = string.Join("\n", provider.Name, provider.Endpoint, "model", "local", "test");

        string lease = MetamagicVerifier.Hash(leaseText);

        IList<AITool> tools = [_read];

        ChatOptions options = new() { Tools = tools };

        string schema = PromptCachePlanner.ComputeToolSchemaDigest(tools).ToLowerInvariant();

        // Each of the five schema fields has a four-byte length prefix, even when absent.
        int schemaBytes = 5 * sizeof(int) + Encoding.UTF8.GetByteCount(_read.Name + _read.Description
            + ModelTokenEstimator.FormatValue(_read.AdditionalProperties) + _read.JsonSchema.GetRawText()
            + _read.ReturnJsonSchema?.GetRawText());

        int schemas = 0;

        bool Current()
        {
            schemas++;

            return MetamagicSelection.OperationDigest(options) == schema;
        }

        string[] files = ["a.txt", "b.txt", "c.txt", "d.txt"];

        var inputs = files.Select(path => Receipt(path).Evidence.Input).ToArray();

        const int samples = 13;

        foreach (int size in new[] { 4, 8 })
        {
            string nodes = ExtendedNodes + string.Concat(Enumerable.Range(0, size - 4).Select(i =>
                "," + EmptyBranch.Replace("\"empty\"", $"\"empty{i}\"", StringComparison.Ordinal)));

            foreach (bool graph in new[] { false, true })
            {
                long[,] elapsed = new long[3, samples];

                long[,] allocated = new long[3, samples];

                int[] hashed = new int[3];

                for (int sample = -1; sample < samples; sample++)
                {
                    var selection = new MetamagicSelection(MetamagicHarness.ReadChain, _workspace.Root, recheck: Authorized);

                    var attempt = CreateAttempt(selection, Current);

                    if (graph) Assert.IsType<MetamagicAttempt.AuthoredPlan>(Author(attempt, nodes: nodes).Value);
                    else Assert.True(selection.Reserve("author"));

                    HashSet<Guid> seen = [];

                    for (int hop = 0; hop < 3; hop++)
                    {
                        // Reload an unrelated preference between settled effects. The measured
                        // path still performs one lease probe and two exact authority reads.
                        settings.Features = settings.Features with { Guild = hop == 1, Covenant = hop == 2 };

                        var receipt = Receipt(files[hop]);

                        reads = schemas = probe.Count = 0;

                        int thread = System.Environment.CurrentManagedThreadId;

                        long before = GC.GetAllocatedBytesForCurrentThread();

                        long start = Stopwatch.GetTimestamp();

                        var callback = graph ? attempt.Settle(hop, receipt, true) : Fixed();

                        if (callback is null || !await MetamagicSelection.MatchesRuntimeAsync(inspector, settings, provider,
                            "model", "digest", lease, CancellationToken.None) || !await Authorized(CancellationToken.None))
                            throw new InvalidOperationException("Invalid measurement fixture");

                        bool consumed = graph ? attempt.TryConsume(callback) : Current()
                            && callback.Prerequisite!.IsCurrent()
                            && ((MetamagicAttempt.ReadDecision)callback.Decision).Input.IsCurrent()
                            && callback.Ancestors.All(static input => input.IsCurrent());

                        bool handoff = await attempt.CheckAuthority!(CancellationToken.None);

                        long ticks = Stopwatch.GetTimestamp() - start;

                        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;

                        Assert.Equal(thread, System.Environment.CurrentManagedThreadId);

                        Assert.True(consumed && handoff);

                        Assert.Equal((1, 2, 2), (probe.Count, reads, schemas));

                        Assert.Equal(files[hop + 1], ((MetamagicAttempt.ReadDecision)callback.Decision).Successor.RelativePath);

                        hashed[hop] = schemas * schemaBytes + Encoding.UTF8.GetByteCount(leaseText + callback.Decision.CallId);

                        if (sample >= 0)
                        {
                            elapsed[hop, sample] = ticks;

                            allocated[hop, sample] = bytes;
                        }

                        MetamagicAttempt.Callback? Fixed()
                        {
                            MetamagicAttempt.ReadArguments expected = new(files[hop], 1, 1);

                            if (receipt.ReceiptId == Guid.Empty || !seen.Add(receipt.ReceiptId)
                                || !expected.Matches(receipt.Evidence) || receipt.Evidence.Input != inputs[hop]) return null;

                            MetamagicAttempt.ReadDecision decision = new(Guid.NewGuid(), hop, expected,
                                new(files[hop + 1], 1, 1), inputs[hop + 1]);

                            return selection.Reserve(decision.CallId)
                                ? new(decision, receipt.ReceiptId, inputs[hop]) { Ancestors = inputs[..hop] } : null;
                        }
                    }
                }

                for (int hop = 0; hop < 3; hop++)
                {
                    long Median(long[,] values) => Enumerable.Range(0, samples).Select(i => values[hop, i]).Order().ElementAt(samples / 2);

                    output.WriteLine($"graph={graph} nodes={size} facts={hop + 1} probes={probe.Count} reads={reads} " +
                        $"hashed={hashed[hop]} allocated={Median(allocated)} us={Median(elapsed) * 1e6 / Stopwatch.Frequency:F1}");
                }
            }
        }
    }

    private sealed class RuntimeProbe : ILocalRuntimeAdapter
    {
        internal int Count { get; set; }

        public string AdapterId => LocalRuntimeAdapterCatalog.Ollama;

        public Task<Result<LocalRuntimeInspection>> InspectAsync(LocalRuntimeSettings runtime, CancellationToken cancellationToken)
        {
            Count++;

            return Task.FromResult(Result<LocalRuntimeInspection>.Success(
                new("test", new(false, false, false), [new("model", "digest", null, null)])));
        }

        public Task<Result> RetainModelAsync(LocalRuntimeSettings runtime, string model, TimeSpan retention, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
