using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Api;

[Collection("ApiHost")]
public sealed class MetamagicLifecycleTests
{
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

        string status = await client.GetStringAsync(path);

        Assert.DoesNotContain(Hash("facts"), status);

        Assert.DoesNotContain(Hash("workspace"), status);
    }
}
