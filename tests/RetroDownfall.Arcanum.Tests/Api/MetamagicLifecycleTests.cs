using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Tests.Fixtures;
using RetroDownfall.Arcanum.Tests.Intelligence;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Api;

[Collection("ApiHost")]
public sealed class MetamagicLifecycleTests
{
    [SkippableFact]
    public async Task Local_selection_is_explicit_persistent_and_stale_after_ordinary_even_if_restored()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        await using var factory = new ArcanumWebApplicationFactory();

        using var client = factory.CreateAuthenticatedClient();

        await using var scope = factory.Services.CreateAsyncScope();

        var store = scope.ServiceProvider.GetRequiredService<MetamagicStore>();

        var registry = scope.ServiceProvider.GetRequiredService<InferenceWorkRegistry>();

        Task<InferenceWorkRegistry.Work> Begin(bool forward = false) =>
            InferenceWorkEndpoints.BeginAsync(new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
            }, registry, new("Inspect the source", WorkingDirectory: factory.TempHome, SessionId: Guid.NewGuid(),
                ForwardClientTools: forward));

        var prior = await Begin();

        Assert.Null(prior.Metamagic);

        Assert.True((await store.ExecuteAsync(new(Guid.NewGuid(), 0, "local", Guid.NewGuid()), default)).IsFailure);

        var enable = new MetamagicCommand(Guid.NewGuid(), 0, "local");

        var result = await store.ExecuteAsync(enable, default);

        Assert.True(result.IsSuccess);

        var digest = MetamagicManifest.Decode(MetamagicChainTests.SequenceManifest).Value.Compile().Value.Digest;

        Assert.Equal("local", result.Value.Reason);

        Assert.Equal(digest, result.Value.EffectiveRevision);

        Assert.Empty(result.Value.Qualifications);

        Assert.Null(result.Value.Contract);

        Assert.Null(await store.PinAsync(null, default));

        Assert.Null(prior.Metamagic);

        await prior.SettleAsync();

        Assert.Equal(1, (await store.ExecuteAsync(enable, default)).Value.Generation);

        Assert.True((await store.ExecuteAsync(new(Guid.NewGuid(), 0, "ordinary"), default)).IsFailure);

        var firstTurn = await InferenceWorkEndpoints.BeginAsync(new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
        }, registry, new("New session", WorkingDirectory: factory.TempHome));

        Assert.Equal(digest, firstTurn.Metamagic?.Harness.Digest);

        await firstTurn.SettleAsync();

        var forwarded = await Begin(true);

        Assert.Null(forwarded.Metamagic);

        await forwarded.SettleAsync();

        var active = await Begin();

        var selected = Assert.IsType<MetamagicSelection>(active.Metamagic);

        Assert.Equal(digest, selected.Harness.Digest);

        Assert.True(await selected.CheckAuthority!(default));

        var ordinary = (await store.ExecuteAsync(new(Guid.NewGuid(), 1, "ordinary"), default)).Value;

        Assert.Equal("ordinary", ordinary.EffectiveRevision);

        Assert.Equal(digest, ordinary.PreviousRevision);

        Assert.False(await selected.CheckAuthority!(default));

        var restored = (await store.ExecuteAsync(new(Guid.NewGuid(), 2, "rollback"), default)).Value;

        Assert.Equal("local", restored.Reason);

        Assert.False(await selected.CheckAuthority!(default));

        await active.SettleAsync();
    }

    [Fact]
    public void Local_selection_rejects_changed_programs_and_preserves_legacy_ordinary_records()
    {
        var json = MetamagicJson.Default.MetamagicPublication;

        const string legacy = """{"generation":1,"active":null,"previous":null}""";

        var state = JsonSerializer.Deserialize(legacy, json)!;

        Assert.Equal(legacy, JsonSerializer.Serialize(state, json));

        var records = new Dictionary<Guid, MetamagicAttestation?>();

        var stale = state with { LocalRevision = new string('a', 64) };

        Assert.Equal("ineligible", stale.Describe(null, records).Reason);

        Assert.Null(stale.SelectedLocal);

        var stopped = stale.Select(new(Guid.NewGuid(), 1, "ordinary"), records).Value;

        Assert.True(stopped.Select(new(Guid.NewGuid(), 2, "rollback"), records).IsFailure);
    }

    [Fact]
    public void Metamagic_settings_survive_reload_and_restart_without_rewriting_feature_requests()
    {
        string path = Path.GetTempFileName();

        try
        {
            CheckSettings(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void CheckSettings(string path)
    {
        File.WriteAllText(path, "{}");

        var verifier = new MetamagicVerifier("test");

        string? initial = null;

        using var configuration = new ConfigurationManager();

        configuration.AddJsonFile(path, optional: true, reloadOnChange: false);

        static ServiceProvider Bind(IConfiguration configuration) =>
            new ServiceCollection().Configure<ArcanumSettings>(configuration.GetSection("Arcanum")).BuildServiceProvider();

        using var host = Bind(configuration);

        var current = host.GetRequiredService<IOptionsMonitor<ArcanumSettings>>();

        foreach (var (guild, covenant) in new[] { (false, false), (true, false), (true, true), (false, true), (false, false) })
        {
            string json = new JsonObject
            {
                ["Arcanum"] = new JsonObject
                {
                    ["Features"] = new JsonObject { ["Guild"] = guild, ["Covenant"] = covenant },
                },
            }.ToJsonString();

            File.WriteAllText(path, json);

            ((IConfigurationRoot)configuration).Reload();

            using var restarted = new ConfigurationManager();

            restarted.AddJsonFile(path);

            using var fresh = Bind(restarted);

            foreach (var settings in new[] { current.CurrentValue, fresh.GetRequiredService<IOptions<ArcanumSettings>>().Value })
            {
                initial ??= verifier.Contract(settings);

                Assert.Equal(initial, verifier.Contract(settings));

                Assert.Equal((guild, covenant), (settings.Features.Guild, settings.Features.Covenant));

                Assert.NotEqual(initial, verifier.Contract(settings with { DefaultModel = "changed" }));
            }

            Assert.Equal(json, File.ReadAllText(path));
        }
    }

    private sealed class Inspector : ILocalRuntimeAdapter
    {
        public string AdapterId => "ollama";

        internal string Digest { get; set; } = MetamagicVerifier.Hash("model");

        public Task<Result<LocalRuntimeInspection>> InspectAsync(LocalRuntimeSettings runtime, CancellationToken cancellationToken) =>
            Task.FromResult(Result<LocalRuntimeInspection>.Success(new("1", new(false, false, false),
                [new("fixture", Digest, null, null)])));

        public Task<Result> RetainModelAsync(LocalRuntimeSettings runtime, string model, TimeSpan retention, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Qualification must not change residency.");
    }

    [Fact]
    public async Task Loaded_model_evidence_is_independent_of_tokenizer_support_and_checks_runtime_identity()
    {
        var adapter = new Inspector();

        var settings = new ArcanumSettings
        {
            LocalRuntimes = [new() { Id = "runtime", Adapter = "ollama", ManagementEndpoint = "http://127.0.0.1:11434" }],
        };

        var provider = new ProviderSettings { Name = "local", Endpoint = "http://127.0.0.1:11434/v1", LocalRuntimeId = "runtime" };

        var inspector = new LocalRuntimeInspector([adapter]);

        var expected = MetamagicVerifier.Hash("model");

        string lease = MetamagicVerifier.Hash(string.Join("\n", provider.Name, provider.Endpoint, "fixture", "runtime", "1"));

        Task<bool> Check() => MetamagicSelection.MatchesRuntimeAsync(inspector, settings, provider, "fixture", expected, lease, default);

        Assert.True(await Check());

        adapter.Digest = MetamagicVerifier.Hash("replaced");

        Assert.False(await Check());

        adapter.Digest = expected;

        provider.Endpoint = "http://127.0.0.1:9999/v1";

        Assert.False(await Check());
    }

    [SkippableFact]
    public async Task Search_manifest_is_inactive_until_selected_and_cannot_escape_scope_or_revocation()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        await using var factory = new ArcanumWebApplicationFactory();

        factory.ServiceOverrides = services =>
            services.AddSingleton(new MetamagicVerifier(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())));

        using var client = factory.CreateAuthenticatedClient();

        using var status = JsonDocument.Parse(await client.GetStringAsync("/api/metamagic"));

        var contract = status.RootElement.GetProperty("data").GetProperty("contract").GetString()!;

        var manifest = MetamagicManifest.Decode(MetamagicQualificationEndpointTests.ScopedRead).Value;

        var graph = manifest.Compile().Value;

        string hash = MetamagicVerifier.Hash("fixture");

        MetamagicBinding binding = new(Guid.NewGuid(), hash, contract, MetamagicVerifier.ProtocolV2,
            MetamagicVerifier.GradingV2, hash, hash, hash, hash, hash, hash, hash, graph.Digest,
            manifest.Lineage[^1].Parent, graph.PatchDigest!, manifest);

        await using var transport = new ScriptedMcpClient(1);

        using var schema = JsonDocument.Parse("{}");

        var read = new McpBridgeTool("read_file", "read", schema.RootElement, transport, 4096);

        var other = new McpBridgeTool("unrelated", "other", schema.RootElement, transport, 4096);

        var changed = new McpBridgeTool("read_file", "changed", schema.RootElement, transport, 4096);

        var selectedRead = new MetamagicSelection(graph, factory.TempHome, binding: binding with
        {
            Workspace = MetamagicVerifier.Hash(factory.TempHome),
            Tools = PromptCachePlanner.ComputeToolSchemaDigest([read]),
        });

        Assert.True(selectedRead.Compatible(new() { Tools = [other, read] }, factory.TempHome, out _));

        Assert.False(selectedRead.Compatible(new() { Tools = [changed] }, factory.TempHome, out _));

        Assert.False(selectedRead.Compatible(new() { Tools = [read, changed] }, factory.TempHome, out _));

        Assert.False(selectedRead.Compatible(new() { Tools = [read] }, "different", out _));

        var evidence = Encoding.ASCII.GetBytes("arcanum.metamagic.receipts.v2\0" + graph.Digest + graph.PatchDigest + "fixture");

        var score = new MetamagicMeasurement("pass", 1024, 0, -0.03, 0.22, 0.13, -1, -1, 0.11, -0.01,
            3500, 1.01, 0.95, 0, 0, 0, 0, 0, 300, null, Convert.ToHexStringLower(SHA256.HashData(evidence)));

        await using var scope = factory.Services.CreateAsyncScope();

        var store = scope.ServiceProvider.GetRequiredService<MetamagicStore>();

        foreach (string stage in new[] { "reserve", "expose", "complete" })
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new MetamagicAttestation(stage, binding,
                stage == "complete" ? score : null), MetamagicJson.Default.MetamagicAttestation);

            var signature = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

            Assert.True((await store.AttestAsync(new(payload, signature, stage == "complete" ? evidence : null), default)).IsSuccess);
        }

        Assert.Null(await store.PinAsync(null, default));

        Assert.True((await store.ExecuteAsync(new(Guid.NewGuid(), 0, "activate", binding.Id), default)).IsSuccess);

        Assert.Equal(binding, await store.PinAsync(null, default));

        var registry = scope.ServiceProvider.GetRequiredService<InferenceWorkRegistry>();

        async Task<InferenceWorkRegistry.Work> Begin(string prompt) =>
            await InferenceWorkEndpoints.BeginAsync(new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
            }, registry, new(prompt, SessionId: Guid.NewGuid(), WorkingDirectory: factory.TempHome));

        var miss = await Begin("Read `src/Root.cs` to find the next target.");

        Assert.Null(miss.Metamagic);

        await miss.SettleAsync();

        var hit = await Begin("If `src/Root.cs` is readable, inspect `src/Version.cs`.");

        var selected = Assert.IsType<MetamagicSelection>(hit.Metamagic);

        Assert.Equal(graph.Digest, selected.Harness.Digest);

        Assert.True(await selected.CheckAuthority!(default));

        Assert.True((await store.ExecuteAsync(new(Guid.NewGuid(), 1, "revoke", binding.Id), default)).IsSuccess);

        Assert.False(await selected.CheckAuthority!(default));

        await hit.SettleAsync();
    }

    [SkippableFact]
    public async Task One_exposure_per_workload_then_exact_selection_rollback_and_revocation()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        await using var factory = new ArcanumWebApplicationFactory();

        factory.ServiceOverrides = services =>
            services.AddSingleton(new MetamagicVerifier(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())));

        using var client = factory.CreateAuthenticatedClient();

        const string path = "/api/metamagic";

        using var response = JsonDocument.Parse(await client.GetStringAsync(path));

        var contract = response.RootElement.GetProperty("data").GetProperty("contract").GetString()!;

        static string Hash(string input) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

        var guarded = MetamagicHarness.Guarded;

        var combined = MetamagicHarness.Combined;

        MetamagicBinding Bind(MetamagicHarness graph) => new(Guid.NewGuid(), Hash("set" + graph.Digest),
            contract, MetamagicVerifier.Protocol, MetamagicVerifier.Grading, Hash("fixture"), Hash("suite"),
            Hash("model"), Hash("lease"), Hash("tools"), Hash("workspace"), Hash("seal"), graph.Digest,
            MetamagicHarness.Baseline.Digest, graph.PatchDigest!);

        var first = Bind(guarded);

        var second = Bind(combined);

        var result = new MetamagicMeasurement("pass", 1024, 0, -0.03, 0.22, 0.13, -1, -1, 0.11, -0.01,
            3500, 1.01, 0.95, 0, 0, 0, 0, 0, 300, null, Hash("facts"));

        async Task<HttpStatusCode> Step(MetamagicBinding binding, string step, MetamagicMeasurement? measurement = null)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new MetamagicAttestation(step, binding, measurement),
                MetamagicJson.Default.MetamagicAttestation);

            var signed = new MetamagicEnvelope(bytes, key.SignData(bytes, HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence));

            string wire = JsonSerializer.Serialize(signed, MetamagicJson.Default.MetamagicEnvelope);

            if (step == "complete")
            {
                var doc = System.Text.Json.Nodes.JsonNode.Parse(wire)!;

                doc["evidence"] = Convert.ToBase64String("facts"u8);

                wire = doc.ToJsonString();
            }

            using var reply = await client.PostAsync(path + "/qualification", new StringContent(
                wire, Encoding.UTF8, "application/json"));

            return reply.StatusCode;
        }

        async Task<string?> Select(string action, long generation, Guid? target = null)
        {
            var command = new MetamagicCommand(Guid.NewGuid(), generation, action, target);

            using var reply = await client.PostAsync(path + "/selection", new StringContent(
                JsonSerializer.Serialize(command, MetamagicJson.Default.MetamagicCommand), Encoding.UTF8, "application/json"));

            if (!reply.IsSuccessStatusCode) return null;

            using var body = JsonDocument.Parse(await reply.Content.ReadAsStringAsync());

            return body.RootElement.GetProperty("data").GetProperty("effectiveRevision").GetString();
        }

        Assert.Equal(HttpStatusCode.BadRequest, await Step(first with { Patch = Hash("changed") }, "reserve"));

        Assert.Equal(HttpStatusCode.Conflict, await Step(first, "expose"));

        foreach (var binding in new[] { first, second })
        {
            Assert.Equal(HttpStatusCode.OK, await Step(binding, "reserve"));

            Assert.Equal(HttpStatusCode.Conflict, await Step(binding, "complete", result));

            Assert.Equal(HttpStatusCode.OK, await Step(binding, "expose"));

            Assert.Equal(HttpStatusCode.Conflict, await Step(binding, "expose"));

            Assert.Null(await Select("activate", 0, binding.Id));

            Assert.Equal(HttpStatusCode.BadRequest, await Step(binding, "complete", result with { Evidence = Hash("swap") }));

            Assert.Equal(HttpStatusCode.OK, await Step(binding, "complete", result));

            Assert.Equal(HttpStatusCode.Conflict, await Step(binding, "complete", result));
        }

        Assert.Equal(guarded.Digest, await Select("activate", 0, first.Id));

        async Task<MetamagicBinding?> Pin(Guid? id = null)
        {
            await using var scope = factory.Services.CreateAsyncScope();

            var store = scope.ServiceProvider.GetRequiredService<MetamagicStore>();

            return await store.PinAsync(id, default);
        }

        Assert.Equal(first, await Pin());

        var settings = factory.Services.GetRequiredService<IOptionsMonitor<ArcanumSettings>>().CurrentValue;

        var original = settings.Features;

        try
        {
            settings.Features = original with { Guild = !original.Guild, Covenant = !original.Covenant };

            Assert.Equal(first, await Pin());

            Assert.Equal(first, await Pin(first.Id));
        }
        finally
        {
            settings.Features = original;
        }

        Assert.Equal(combined.Digest, await Select("activate", 1, second.Id));

        Assert.Equal(second, await Pin());

        Assert.Equal(first, await Pin(first.Id));

        Assert.Equal(guarded.Digest, await Select("rollback", 2));

        Assert.Equal("ordinary", await Select("revoke", 3, first.Id));

        Assert.Null(await Pin(first.Id));

        Assert.Null(await Pin());

        Assert.Null(await Select("activate", 4, first.Id));

        Assert.Equal(HttpStatusCode.Conflict, await Step(first with { Id = Guid.NewGuid() }, "reserve"));

        var failed = Bind(guarded) with { Workload = Hash("fresh") };

        Assert.Equal(HttpStatusCode.OK, await Step(failed, "reserve"));

        Assert.Equal(HttpStatusCode.OK, await Step(failed, "expose"));

        Assert.Equal(HttpStatusCode.OK, await Step(failed, "complete", result with { Decision = "inconclusive" }));

        Assert.Null(await Select("activate", 4, failed.Id));

        string local = MetamagicManifest.Decode(MetamagicChainTests.SequenceManifest).Value.Compile().Value.Digest;

        Assert.Equal(local, await Select("local", 4));

        Assert.Null(await Pin());

        Assert.Equal(combined.Digest, await Select("activate", 5, second.Id));

        Assert.Equal(local, await Select("rollback", 6));

        Assert.Equal(combined.Digest, await Select("rollback", 7));

        Assert.Equal("ordinary", await Select("revoke", 8, second.Id));

        Assert.Null(await Pin());

        string status = await client.GetStringAsync(path);

        Assert.DoesNotContain(Hash("facts"), status);

        Assert.DoesNotContain(Hash("workspace"), status);
    }
}
