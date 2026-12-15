using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Cli.Infrastructure;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Hosting;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Intelligence.Spells;
using RetroDownfall.Arcanum.Core.Mcp;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Conclave;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Workspaces;

namespace RetroDownfall.Arcanum.Tests.Cli;

[Trait("Category", "Integration")]
[Collection("GlobalConsole")]
public sealed class SpellCommandTests
{
    [Fact]
    public void Spell_list_calls_get_spells_with_workspace_query()
    {
        SpellSummary summary = new("greet", "Say hello", SpellSource.Workspace, ["demo"]);

        RecordingHandler handler = new(_ => CreateResponse(
            new ApiResponse<SpellSummary[]>([summary], true, null),
            ArcanumJsonContext.Default.ApiResponseSpellSummaryArray));

        CliTestResult result = RunCommand(handler, ["spell", "list", "--workspace", "/tmp/ws"]);

        Assert.Equal(0, result.ExitCode);

        HttpRequestMessage request = Assert.Single(handler.Requests);

        Assert.Equal(HttpMethod.Get, request.Method);

        Assert.Equal("/api/spells", request.RequestUri!.AbsolutePath);

        Assert.Contains("workspace=", request.RequestUri!.Query, StringComparison.Ordinal);
    }

    /// <summary>
    /// Every <c>Result.IsFailure</c> exit in this file returned the generic exit code, so a
    /// server-down failure was indistinguishable from a real domain failure. Routed through
    /// <c>CliFailureExit</c>, a <c>Connection.*</c> failure now exits 3 and names the address tried.
    /// A non-default port is configured (rather than asserting the harness's own default address)
    /// so the assertion is load-bearing on <c>SpellCommands.WriteError</c> actually reading
    /// <c>Arcanum:Host</c>, not just coinciding with a hardcoded default.
    /// </summary>
    [Fact]
    public void Spell_list_reports_a_network_failure_and_names_the_configured_base_address()
    {
        const int ConfiguredPort = 19999;

        RecordingHandler handler = new(_ => throw new HttpRequestException("Connection refused"));

        CliTestResult result = RunCommand(
            handler,
            ["spell", "list"],
            configureServices: services => services.Configure<ArcanumSettings>(s => s.Host.Port = ConfiguredPort));

        Assert.Equal((int)CliExitCode.NetworkError, result.ExitCode);

        string expectedAddress = ArcanumLocalApiAddress.ResolveBaseUrl(new HostSettings { Port = ConfiguredPort });

        Assert.Contains(expectedAddress, result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Spell_get_binds_name_argument()
    {
        SpellDetail detail = new(
            "greet",
            "Say hello",
            SpellSource.Workspace,
            [],
            null,
            null,
            "Hello!",
            null,
            null,
            [],
            [],
            "/tmp/ws",
            "/tmp/ws/spells/greet/SPELL.md");

        SpellSummary summary = new("greet", "Say hello", SpellSource.Workspace, []);
        RecordingHandler handler = new(request =>
            request.RequestUri!.AbsolutePath == "/api/spells"
                ? CreateResponse(
                    new ApiResponse<SpellCatalogPage>(
                        new SpellCatalogPage([summary], false, null, null),
                        true,
                        null),
                    ArcanumJsonContext.Default.ApiResponseSpellCatalogPage)
                : CreateResponse(
                    new ApiResponse<SpellDetail>(detail, true, null),
                    ArcanumJsonContext.Default.ApiResponseSpellDetail));

        CliTestResult result = RunCommand(handler, ["spell", "show", "greet"]);

        Assert.Equal(0, result.ExitCode);

        Assert.Equal(3, handler.Requests.Count);

        Assert.Contains(
            "paged=true",
            handler.Requests[0].RequestUri!.Query,
            StringComparison.Ordinal);

        HttpRequestMessage request = handler.Requests[^1];

        Assert.Equal("/api/spells/greet", request.RequestUri!.AbsolutePath);
    }

    [Fact]

    public void Spell_get_end_of_options_preserves_name_equal_to_private_launcher_flag()
    {
        const string SpellName = "--arcanum-deep-link";

        SpellDetail detail = Detail(SpellName, "/tmp/ws");

        RecordingHandler handler = new(_ => CreateResponse(
            new ApiResponse<SpellDetail>(detail, true, null),
            ArcanumJsonContext.Default.ApiResponseSpellDetail));

        FakeResourceCatalog resources = new()
        {
            SpellResult = ResourceSelectionResult<SpellSummary>.Selected(
                new SpellSummary(
                    SpellName,
                    "A valid hyphenated Spell name.",
                    SpellSource.Workspace,
                    [])),
        };

        CliTestResult result = RunCommand(
            handler,
            ["spell", "show", "--", SpellName],
            resources);

        Assert.Equal((int)CliExitCode.Success, result.ExitCode);

        Assert.Equal(1, resources.SpellSelectionCount);

        HttpRequestMessage request = Assert.Single(handler.Requests);

        Assert.EndsWith(
            "/api/spells/--arcanum-deep-link",
            request.RequestUri!.AbsolutePath,
            StringComparison.Ordinal);

        Assert.DoesNotContain(
            "Command Center application link",
            result.Output + result.Error,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Spell_get_resolves_workspace_id_to_server_path_before_spell_calls()
    {
        const string WorkspaceId = "workspace-opaque-42";

        const string WorkspacePath = "/server/workspaces/Spell Lab";

        SpellDetail detail = Detail("greet", WorkspacePath);

        RecordingHandler handler = new(_ => CreateResponse(
            new ApiResponse<SpellDetail>(detail, true, null),
            ArcanumJsonContext.Default.ApiResponseSpellDetail));

        FakeResourceCatalog resources = new()
        {
            WorkspaceResult = ResourceSelectionResult<WorkspaceInfo>.Selected(
                Workspace(WorkspaceId, WorkspacePath)),

            SpellResult = ResourceSelectionResult<SpellSummary>.Selected(
                new SpellSummary(
                    "greet",
                    "Say hello",
                    SpellSource.Workspace,
                    [])),
        };

        CliTestResult result = RunCommand(
            handler,
            ["spell", "show", "greet", "--workspace", WorkspaceId],
            resources);

        Assert.Equal(0, result.ExitCode);

        Assert.Equal(WorkspaceId, resources.WorkspaceIdentifier);

        Assert.Equal(WorkspacePath, resources.SpellWorkspace);

        HttpRequestMessage request = Assert.Single(handler.Requests);

        Assert.Equal("/api/spells/greet", request.RequestUri!.AbsolutePath);

        Assert.Contains(
            $"workspace={Uri.EscapeDataString(WorkspacePath)}",
            request.RequestUri.Query,
            StringComparison.Ordinal);

        Assert.DoesNotContain(
            WorkspaceId,
            request.RequestUri.Query,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Spell_get_workspace_cancel_or_error_stops_before_spell_calls(
        bool cancelled)
    {
        const string WorkspaceId = "workspace-opaque-42";

        RecordingHandler handler = new();

        FakeResourceCatalog resources = new()
        {
            WorkspaceResult = cancelled
                ? ResourceSelectionResult<WorkspaceInfo>.Cancelled()
                : ResourceSelectionResult<WorkspaceInfo>.Failure(
                    "The workspace is unavailable."),

            SpellResult = ResourceSelectionResult<SpellSummary>.Selected(
                new SpellSummary(
                    "greet",
                    "Say hello",
                    SpellSource.Workspace,
                    [])),
        };

        CliTestResult result = RunCommand(
            handler,
            ["spell", "show", "greet", "--workspace", WorkspaceId],
            resources);

        Assert.Equal(cancelled ? 0 : 1, result.ExitCode);

        Assert.Equal(WorkspaceId, resources.WorkspaceIdentifier);

        Assert.Equal(0, resources.SpellSelectionCount);

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void Spell_delete_requires_workspace_without_calling_api()
    {
        RecordingHandler handler = new();

        CliTestResult result = RunCommand(handler, ["spell", "delete", "greet"]);

        Assert.Equal((int)CliExitCode.ConfigurationError, result.ExitCode);

        Assert.Empty(handler.Requests);
    }

    /// <summary>An irreversible delete must ask before it acts.</summary>
    [Fact]
    public void Spell_delete_requires_confirmation_before_sending_request()
    {
        RecordingHandler handler = new();

        CliTestResult result = RunCommand(handler, ["spell", "delete", "greet", "--workspace", "/tmp/demo"]);

        Assert.Equal((int)CliExitCode.ConfigurationError, result.ExitCode);

        Assert.Empty(handler.Requests);

        Assert.Contains("--yes", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Spell_delete_binds_name_when_confirmed()
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

        CliTestResult result = RunCommand(
            handler,
            ["--yes", "spell", "delete", "greet", "--workspace", "/tmp/demo"]);

        Assert.Equal(0, result.ExitCode);

        HttpRequestMessage request = Assert.Single(handler.Requests);

        Assert.Equal(HttpMethod.Delete, request.Method);

        Assert.Equal("/api/spells/greet", request.RequestUri!.AbsolutePath);
    }

    [Fact]
    public void Spell_execute_reports_the_host_stop_as_cancellation()
    {
        RecordingHandler handler = new(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                """
                {"data":null,"isSuccess":false,"error":{"code":"Hub.InferenceStopped","message":"The inference was stopped by the operator."}}
                """, System.Text.Encoding.UTF8, "application/json"),
        });

        CliTestResult result = RunCommand(handler, ["spell", "execute", "greet", "--input", "hi there"]);

        Assert.Equal(130, result.ExitCode);

        Assert.Contains("The inference was stopped by the operator.", result.Error, StringComparison.Ordinal);

        Assert.Equal(string.Empty, result.Output.Trim());
    }

    [Fact]
    public void Spell_execute_posts_prompt_and_prints_response()
    {
        PromptResponseDto response = new("Hello, world!", null);

        RecordingHandler handler = new(_ => CreateResponse(
            new ApiResponse<PromptResponseDto>(response, true, null),
            ArcanumJsonContext.Default.ApiResponsePromptResponseDto));

        CliTestResult result = RunCommand(handler, ["spell", "execute", "greet", "--input", "hi there"]);

        Assert.Equal(0, result.ExitCode);

        HttpRequestMessage request = Assert.Single(handler.Requests);

        Assert.Equal(HttpMethod.Post, request.Method);

        Assert.Equal("/api/spells/greet/execute", request.RequestUri!.AbsolutePath);

        string body = ReadBody(request);

        Assert.Contains("\"prompt\":\"hi there\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Spell_create_merges_repeated_tag_flags_into_a_single_array()
    {
        RecordingHandler handler = new(_ => CreateResponse(
            new ApiResponse<bool>(true, true, null),
            ArcanumJsonContext.Default.ApiResponseBoolean));

        CliTestResult result = RunCommand(
            handler,
            ["spell", "create", "--name", "greet", "--workspace", "/tmp/ws", "--tag", "a", "--tag", "b", "--tag", "c"]);

        Assert.Equal(0, result.ExitCode);

        HttpRequestMessage request = Assert.Single(handler.Requests);

        string body = ReadBody(request);

        Assert.Contains("\"tags\":[\"a\",\"b\",\"c\"]", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Spell_search_binds_query_options()
    {
        RecordingHandler handler = new(_ => CreateResponse(
            new ApiResponse<SpellSummary[]>([], true, null),
            ArcanumJsonContext.Default.ApiResponseSpellSummaryArray));

        CliTestResult result = RunCommand(handler, ["spell", "search", "--query", "greet", "--tag", "demo"]);

        Assert.Equal(0, result.ExitCode);

        HttpRequestMessage request = Assert.Single(handler.Requests);

        Assert.Equal("/api/spells/search", request.RequestUri!.AbsolutePath);

        Assert.Contains("q=greet", request.RequestUri!.Query, StringComparison.Ordinal);

        Assert.Contains("tag=demo", request.RequestUri!.Query, StringComparison.Ordinal);
    }

    [Fact]
    public void Spell_search_rejects_an_undocumented_source_without_calling_the_api()
    {
        RecordingHandler handler = new();

        CliTestResult result = RunCommand(handler, ["spell", "search", "--source", "bogus"]);

        Assert.Equal((int)CliExitCode.ConfigurationError, result.ExitCode);

        Assert.Empty(handler.Requests);

        Assert.Contains("--source", result.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// The body preview is capped at 800 characters. An astral-plane character straddling that
    /// boundary must be dropped whole rather than halved into an unpaired surrogate.
    /// </summary>
    [Fact]
    public void Spell_show_body_preview_never_splits_a_surrogate_pair()
    {
        // The emoji occupies chars 799 and 800, so a raw 800-char slice keeps only its high half.
        string body = new string('a', 799) + "\U0001F600" + new string('b', 50);

        SpellDetail detail = new(
            "greet",
            "Say hello",
            SpellSource.Workspace,
            [],
            null,
            null,
            body,
            null,
            null,
            [],
            [],
            "/tmp/ws",
            "/tmp/ws/spells/greet/SPELL.md");

        SpellSummary summary = new("greet", "Say hello", SpellSource.Workspace, []);

        RecordingHandler handler = new(request =>
            request.RequestUri!.AbsolutePath == "/api/spells"
                ? CreateResponse(
                    new ApiResponse<SpellCatalogPage>(
                        new SpellCatalogPage([summary], false, null, null),
                        true,
                        null),
                    ArcanumJsonContext.Default.ApiResponseSpellCatalogPage)
                : CreateResponse(
                    new ApiResponse<SpellDetail>(detail, true, null),
                    ArcanumJsonContext.Default.ApiResponseSpellDetail));

        CliTestResult result = RunCommand(handler, ["spell", "show", "greet"]);

        Assert.Equal(0, result.ExitCode);

        Assert.False(
            Utf16Assert.ContainsLoneSurrogate(result.Output),
            "The spell body preview emitted an unpaired surrogate.");
    }

    /// <summary>
    /// The host reports a failed validation as a successful result carrying <c>IsValid=false</c>; the
    /// command is the only place that can turn it into an exit status, and a validation that can never
    /// fail cannot gate a pipeline.
    /// </summary>
    [Fact]
    public void Validate_returns_nonzero_when_the_host_reports_the_spell_invalid()
    {
        RecordingHandler handler = new(_ => CreateResponse(
            new ApiResponse<SpellValidationResultDto>(
                new SpellValidationResultDto(false, ["frontmatter-problem"], []),
                true,
                null),
            ArcanumJsonContext.Default.ApiResponseSpellValidationResultDto));

        CliTestResult result = RunCommand(handler, ["spell", "validate", "broken"]);

        Assert.Equal((int)CliExitCode.GenericError, result.ExitCode);

        Assert.Contains("frontmatter-problem", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_returns_zero_for_a_valid_spell()
    {
        RecordingHandler handler = new(_ => CreateResponse(
            new ApiResponse<SpellValidationResultDto>(
                new SpellValidationResultDto(true, [], ["a-warning"]),
                true,
                null),
            ArcanumJsonContext.Default.ApiResponseSpellValidationResultDto));

        CliTestResult result = RunCommand(handler, ["spell", "validate", "fine"]);

        Assert.Equal(0, result.ExitCode);

        Assert.Contains("a-warning", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_under_json_writes_the_validation_result_as_the_one_document()
    {
        RecordingHandler handler = new(_ => CreateResponse(
            new ApiResponse<SpellValidationResultDto>(
                new SpellValidationResultDto(false, ["frontmatter-problem"], []),
                true,
                null),
            ArcanumJsonContext.Default.ApiResponseSpellValidationResultDto));

        CliTestResult result = RunCommand(handler, ["--json", "spell", "validate", "broken"]);

        Assert.Equal((int)CliExitCode.GenericError, result.ExitCode);

        using JsonDocument document = JsonDocument.Parse(result.Output);

        Assert.False(document.RootElement.GetProperty("isValid").GetBoolean());

        Assert.Equal("frontmatter-problem", document.RootElement.GetProperty("errors")[0].GetString());
    }

    [Fact]
    public void Update_without_any_field_exits_2_and_sends_nothing()
    {
        RecordingHandler handler = new();

        CliTestResult result = RunCommand(handler, ["spell", "update", "greet", "--workspace", "/tmp/ws"]);

        Assert.Equal((int)CliExitCode.ConfigurationError, result.ExitCode);

        Assert.Empty(handler.Requests);

        Assert.Contains("--description", result.Error, StringComparison.Ordinal);

        Assert.Contains("--tag", result.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// R-327: <c>spell export --output</c> over an existing file asks first and a refusal leaves the
    /// file untouched; a confirmed overwrite goes through a temporary sibling that is not left behind.
    /// </summary>
    [Fact]
    public void Export_prompts_before_overwriting_an_existing_output_file()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            $"arcanum-spell-export-{Guid.NewGuid():N}");

        Directory.CreateDirectory(directory);

        string output = Path.Combine(directory, "spell.json");

        File.WriteAllText(output, "original");

        try
        {
            RecordingPrompt declined = new(answer: false);

            RecordingHandler declinedHandler = new(_ => SpellExportResponse());

            CliTestResult refused = RunCommand(
                declinedHandler,
                ["spell", "export", "greet", "--output", output],
                configureServices: services => UsePrompt(services, declined));

            Assert.Equal(0, refused.ExitCode);

            // The overwrite question is settled before the export is fetched, so a refusal costs no request.
            Assert.Empty(declinedHandler.Requests);

            Assert.Equal("original", File.ReadAllText(output));

            Assert.Contains(
                Path.GetFullPath(output),
                Assert.Single(declined.Questions),
                StringComparison.Ordinal);

            CliTestResult approved = RunCommand(
                new RecordingHandler(_ => SpellExportResponse()),
                ["spell", "export", "greet", "--output", output],
                configureServices: services => UsePrompt(services, new RecordingPrompt(answer: true)));

            Assert.Equal(0, approved.ExitCode);

            Assert.Contains("exported content", File.ReadAllText(output), StringComparison.Ordinal);

            Assert.Equal(
                ["spell.json"],
                Directory.GetFileSystemEntries(directory).Select(Path.GetFileName));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void UsePrompt(ServiceCollection services, IConfirmationPrompt prompt)
    {
        services.RemoveAll<IConfirmationPrompt>();

        services.AddSingleton(prompt);
    }

    private static HttpResponseMessage SpellExportResponse() =>
        CreateResponse(
            new ApiResponse<SpellExportDto>(new SpellExportDto(null, "exported content", []), true, null),
            ArcanumJsonContext.Default.ApiResponseSpellExportDto);

    private sealed class RecordingPrompt(bool answer) : IConfirmationPrompt
    {
        public List<string> Questions { get; } = [];

        public Task<bool> PromptForConfirmationAsync(string question, CancellationToken cancellationToken)
        {
            Questions.Add(question);

            return Task.FromResult(answer);
        }
    }

    private static CliTestResult RunCommand(
        RecordingHandler handler,
        string[] args,
        ICliResourceCatalog? resourceCatalog = null,
        Action<ServiceCollection>? configureServices = null)
    {
        ServiceCollection services = new();

        ConfigurationManager configuration = new();

        CliApplicationFactory.ConfigureCliServices(services, configuration);

        services.RemoveAll<IHttpClientFactory>();

        services.AddSingleton<IHttpClientFactory>(new FakeHttpClientFactory(handler));

        services.RemoveAll<ISecretStore>();

        services.AddSingleton<ISecretStore>(new FakeSecretStore("test-key"));

        CliTestHarness.AddKeyedArcanumResponder(
            services,
            "test-key");

        if (resourceCatalog is not null)
        {
            services.RemoveAll<ICliResourceCatalog>();

            services.AddSingleton(resourceCatalog);
        }

        configureServices?.Invoke(services);

        return CliTestHarness.Run(services, args);
    }

    private static SpellDetail Detail(string name, string workspacePath) =>
        new(
            name,
            "Say hello",
            SpellSource.Workspace,
            [],
            null,
            null,
            "Hello!",
            null,
            null,
            [],
            [],
            workspacePath,
            $"{workspacePath}/spells/{name}/SPELL.md");

    private static WorkspaceInfo Workspace(string id, string path) =>
        new(
            id,
            "Spell Lab",
            path,
            WorkspaceType.Spell,
            new DateTimeOffset(2026, 8, 2, 12, 0, 0, TimeSpan.Zero),
            Persisted: true);

    private static HttpResponseMessage CreateResponse<T>(
        ApiResponse<T> envelope,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<ApiResponse<T>> typeInfo,
        HttpStatusCode status = HttpStatusCode.OK)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(envelope, typeInfo);

        return new HttpResponseMessage(status)
        {
            Content = new ByteArrayContent(json),
        };
    }

    private static string ReadBody(HttpRequestMessage request)
    {
        if (request.Content is null)
        {
            return string.Empty;
        }

        return request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    }

    private sealed class FakeSecretStore(string apiKey) : ISecretStore
    {
        public Task<string?> GetApiKeyAsync() => Task.FromResult<string?>(apiKey);

        public Task<SecretStoreReadResult> GetApiKeyReadResultAsync() =>
            Task.FromResult(SecretStoreReadResult.Ok(apiKey));

        public Task SaveApiKeyAsync(string key) => Task.CompletedTask;

        public Task<string?> GetGrimoireEncryptionSecretAsync() => Task.FromResult<string?>(null);

        public Task SaveGrimoireEncryptionSecretAsync(string encryptionSecret) => Task.CompletedTask;
    }

    private sealed class FakeHttpClientFactory(RecordingHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false)
            {
                BaseAddress = new Uri("http://localhost:5001/"),
            };
    }

    private sealed class FakeResourceCatalog : ICliResourceCatalog
    {
        public ResourceSelectionResult<WorkspaceInfo> WorkspaceResult { get; init; } =
            ResourceSelectionResult<WorkspaceInfo>.Failure(
                "Unexpected workspace selection.");

        public ResourceSelectionResult<SpellSummary> SpellResult { get; init; } =
            ResourceSelectionResult<SpellSummary>.Failure(
                "Unexpected spell selection.");

        public string? WorkspaceIdentifier { get; private set; }

        public string? SpellWorkspace { get; private set; }

        public int SpellSelectionCount { get; private set; }

        public Task<ResourceSelectionResult<WorkspaceInfo>> SelectWorkspaceAsync(
            string? identifier,
            CancellationToken cancellationToken)
        {
            WorkspaceIdentifier = identifier;

            return Task.FromResult(WorkspaceResult);
        }

        public Task<ResourceSelectionResult<SpellSummary>> SelectSpellAsync(
            string? identifier,
            string? workspace,
            CancellationToken cancellationToken)
        {
            SpellSelectionCount++;

            SpellWorkspace = workspace;

            return Task.FromResult(SpellResult);
        }

        public Task<ResourceSelectionResult<CampaignDto>> SelectCampaignAsync(
            string? identifier,
            CancellationToken cancellationToken) =>
            Unexpected<CampaignDto>();

        public Task<ResourceSelectionResult<SessionSummaryDto>> SelectSessionAsync(
            string? identifier,
            CancellationToken cancellationToken) =>
            Unexpected<SessionSummaryDto>();

        public Task<ResourceSelectionResult<EntryDto>> SelectSessionEntryAsync(
            Guid sessionId,
            string? identifier,
            CancellationToken cancellationToken) =>
            Unexpected<EntryDto>();

        public Task<ResourceSelectionResult<PromptSummaryDto>> SelectPromptAsync(
            string? identifier,
            CancellationToken cancellationToken) =>
            Unexpected<PromptSummaryDto>();

        public Task<ResourceSelectionResult<ApprenticeSummaryDto>> SelectApprenticeAsync(
            string? identifier,
            CancellationToken cancellationToken) =>
            Unexpected<ApprenticeSummaryDto>();

        public Task<ResourceSelectionResult<ModelInfoDto>> SelectModelAsync(
            string? identifier,
            CancellationToken cancellationToken) =>
            Unexpected<ModelInfoDto>();

        public Task<ResourceSelectionResult<ProviderInfoDto>> SelectProviderAsync(
            string? identifier,
            CancellationToken cancellationToken) =>
            Unexpected<ProviderInfoDto>();

        public Task<ResourceSelectionResult<McpServerInfo>> SelectMcpServerAsync(
            string? identifier,
            CancellationToken cancellationToken) =>
            Unexpected<McpServerInfo>();

        private static Task<ResourceSelectionResult<T>> Unexpected<T>()
            where T : class =>
            Task.FromResult(
                ResourceSelectionResult<T>.Failure(
                    "Unexpected resource selection."));
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage>? responder = null) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpRequestMessage snapshot = new(request.Method, request.RequestUri);

            if (request.Content is not null)
            {
                byte[] body = request.Content.ReadAsByteArrayAsync(cancellationToken).GetAwaiter().GetResult();

                snapshot.Content = new ByteArrayContent(body);

                foreach (KeyValuePair<string, IEnumerable<string>> contentHeader in request.Content.Headers)
                {
                    snapshot.Content.Headers.TryAddWithoutValidation(contentHeader.Key, contentHeader.Value);
                }
            }

            Requests.Add(snapshot);

            HttpResponseMessage response = responder is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : responder(request);

            return Task.FromResult(response);
        }
    }
}
