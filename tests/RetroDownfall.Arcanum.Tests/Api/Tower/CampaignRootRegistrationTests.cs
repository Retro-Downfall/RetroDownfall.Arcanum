using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Workspaces;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Repositories;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Api.Tower;

[Collection("ApiHost")]
public sealed class CampaignRootRegistrationTests
{
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registered_root_resolves_for_a_bound_session(bool registerAsWorkspace)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        await using ArcanumWebApplicationFactory factory = new();

        using HttpClient client = factory.CreateAuthenticatedClient();

        string directory = Directory.CreateDirectory(Path.Combine(factory.TempHome, "campaign-root")).FullName;

        (Guid campaignId, string registeredPath) = await RegisterAsync(client, directory, registerAsWorkspace);

        Guid sessionId = await CreateBoundSessionAsync(client, campaignId);

        ContextPreviewRequest inspect = new(
            Prompt: "Inspect the Campaign",
            WorkingDirectory: registeredPath,
            SessionId: sessionId,
            CampaignId: campaignId);

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/intelligence/context/inspect",
            inspect,
            ArcanumJsonContext.Default.ContextPreviewRequest);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.Equal(campaignId, factory.FakeIntelligence.LastContextPreviewRequest?.CampaignId);

        Assert.Equal(sessionId, factory.FakeIntelligence.LastContextPreviewRequest?.SessionId);
    }

    [SkippableFact]
    public async Task Inspection_with_an_omitted_directory_refuses_a_replaced_campaign_root()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        await using ArcanumWebApplicationFactory factory = new();

        using HttpClient client = factory.CreateAuthenticatedClient();

        string original = Directory.CreateDirectory(Path.Combine(factory.TempHome, "original")).FullName;

        (Guid campaignId, string registeredPath) = await RegisterAsync(client, original, registerAsWorkspace: false);

        Guid sessionId = await CreateBoundSessionAsync(client, campaignId);

        ContextPreviewRequest inspect = new(Prompt: "Inspect the Campaign", SessionId: sessionId, CampaignId: campaignId);

        using HttpResponseMessage unchanged = await client.PostAsJsonAsync(
            "/api/intelligence/context/inspect", inspect, ArcanumJsonContext.Default.ContextPreviewRequest);

        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);

        Directory.Move(registeredPath, Path.Combine(factory.TempHome, "moved"));

        Directory.CreateDirectory(registeredPath);

        using HttpResponseMessage replaced = await client.PostAsJsonAsync(
            "/api/intelligence/context/inspect", inspect, ArcanumJsonContext.Default.ContextPreviewRequest);

        Assert.Equal(HttpStatusCode.Conflict, replaced.StatusCode);

        Assert.Contains(ErrorCodes.Covenant.CampaignBindingConflict, await replaced.Content.ReadAsStringAsync());
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Inspection_resolves_a_symlink_by_proven_directory_identity(bool aliasIsAncestor)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        Skip.If(OperatingSystem.IsWindows(), "Creating a symlink requires a Windows test account with symlink rights.");

        await using ArcanumWebApplicationFactory factory = new();

        using HttpClient client = factory.CreateAuthenticatedClient();

        string parent = Path.Combine(factory.TempHome, "parent");

        string directory = Directory.CreateDirectory(Path.Combine(parent, "child")).FullName;

        (Guid campaignId, _) = await RegisterAsync(client, directory, registerAsWorkspace: false);

        Guid sessionId = await CreateBoundSessionAsync(client, campaignId);

        string alias = Path.Combine(factory.TempHome, "alias");

        Directory.CreateSymbolicLink(alias, aliasIsAncestor ? parent : directory);

        ContextPreviewRequest inspect = new(
            Prompt: "Inspect the Campaign",
            WorkingDirectory: aliasIsAncestor
                ? Path.Combine(alias, "child")
                : alias + new string(Path.DirectorySeparatorChar, 3),
            SessionId: sessionId,
            CampaignId: campaignId);

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/intelligence/context/inspect", inspect, ArcanumJsonContext.Default.ContextPreviewRequest);

        Assert.Equal(aliasIsAncestor ? HttpStatusCode.OK : HttpStatusCode.Conflict, response.StatusCode);
    }

    [SkippableFact]
    public async Task Moved_physical_root_cannot_be_registered_for_a_second_campaign()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        await using ArcanumWebApplicationFactory factory = new();

        using HttpClient client = factory.CreateAuthenticatedClient();

        string original = Directory.CreateDirectory(Path.Combine(factory.TempHome, "original")).FullName;

        _ = await RegisterAsync(client, original, registerAsWorkspace: false);

        string moved = Path.Combine(factory.TempHome, "moved");

        Directory.Move(original, moved);

        using HttpResponseMessage duplicate = await client.PostAsJsonAsync(
            "/api/campaigns",
            new RegisterCampaignRequest("Second Campaign", moved, WorkspaceType.Campaign, null),
            ArcanumJsonContext.Default.RegisterCampaignRequest);

        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

        Assert.Contains("Campaign.DuplicatePath", await duplicate.Content.ReadAsStringAsync());
    }

    [SkippableFact]
    public async Task Registration_refuses_a_directory_reached_through_a_symlinked_parent()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        Skip.If(OperatingSystem.IsWindows(), "Creating a symlink requires a Windows test account with symlink rights.");

        await using ArcanumWebApplicationFactory factory = new();

        using HttpClient client = factory.CreateAuthenticatedClient();

        string realParent = Path.Combine(factory.TempHome, "real");

        Directory.CreateDirectory(Path.Combine(realParent, "child"));

        string alias = Path.Combine(factory.TempHome, "alias");

        Directory.CreateSymbolicLink(alias, realParent);

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/campaigns",
            new RegisterCampaignRequest("Linked Campaign", Path.Combine(alias, "child"), WorkspaceType.Campaign, null),
            ArcanumJsonContext.Default.RegisterCampaignRequest);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repeating_exact_workspace_registration_recovers_legacy_campaign_only_without_pending_marker(
        bool pendingMarker)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        await using ArcanumWebApplicationFactory factory = new();

        using HttpClient client = factory.CreateAuthenticatedClient();

        string path = Directory.CreateDirectory(Path.Combine(factory.TempHome, "legacy")).FullName;

        Guid legacyId = Guid.NewGuid();

        const string legacyName = "Existing Campaign";

        // Older installations wrote Campaign metadata without any physical identity.
        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            CampaignRepository metadata = ActivatorUtilities.CreateInstance<CampaignRepository>(scope.ServiceProvider);

            DateTimeOffset now = DateTimeOffset.UtcNow;

            Result<Campaign> created = await metadata.AddAsync(new Campaign
            {
                Id = legacyId,
                Name = legacyName,
                Path = path,
                Type = WorkspaceType.Campaign,
                CreatedAt = now,
                UpdatedAt = now,
            });

            Assert.True(created.IsSuccess);
        }

        Guid sessionId = await CreateBoundSessionAsync(client, legacyId);

        ContextPreviewRequest inspect = new(
            Prompt: "Inspect the existing Campaign", WorkingDirectory: path, SessionId: sessionId, CampaignId: legacyId);

        using HttpResponseMessage before = await client.PostAsJsonAsync(
            "/api/intelligence/context/inspect", inspect, ArcanumJsonContext.Default.ContextPreviewRequest);

        Assert.Equal(HttpStatusCode.Conflict, before.StatusCode);

        ApiResponse<ContextPreviewResult> unresolved = (await before.Content.ReadFromJsonAsync(
            ArcanumJsonContext.Default.ApiResponseContextPreviewResult))!;

        Assert.Equal(ErrorCodes.Campaign.PathIdentityRequired, unresolved.Error?.Code);

        Assert.Contains("arcanum workspace register", unresolved.Error?.Message);

        if (pendingMarker)
        {
            string healthy = Directory.CreateDirectory(Path.Combine(factory.TempHome, "healthy")).FullName;

            _ = await RegisterAsync(client, healthy, registerAsWorkspace: false);

            await RecordPendingRestoreMarkerAsync(factory, legacyId, path);
        }

        CreateWorkspaceRequest registration = new(legacyName, path, WorkspaceType.Campaign);

        using HttpResponseMessage repeated = await client.PostAsJsonAsync(
            "/api/workspaces", registration, ArcanumJsonContext.Default.CreateWorkspaceRequest);

        if (pendingMarker)
        {
            Assert.False(repeated.IsSuccessStatusCode);

            using HttpResponseMessage stillUnregistered = await client.PostAsJsonAsync(
                "/api/intelligence/context/inspect", inspect, ArcanumJsonContext.Default.ContextPreviewRequest);

            Assert.Equal(HttpStatusCode.Conflict, stillUnregistered.StatusCode);

            return;
        }

        Assert.Equal(HttpStatusCode.Created, repeated.StatusCode);

        WorkspaceInfo workspace = (await repeated.Content.ReadFromJsonAsync(
            ArcanumJsonContext.Default.ApiResponseWorkspaceInfo))!.Data!;

        Assert.Equal(legacyId, Guid.Parse(workspace.Id));

        using HttpResponseMessage after = await client.PostAsJsonAsync(
            "/api/intelligence/context/inspect", inspect, ArcanumJsonContext.Default.ContextPreviewRequest);

        Assert.Equal(HttpStatusCode.OK, after.StatusCode);

        using HttpResponseMessage duplicate = await client.PostAsJsonAsync(
            "/api/workspaces", registration, ArcanumJsonContext.Default.CreateWorkspaceRequest);

        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
    }

    [SkippableFact]
    public async Task Repeating_workspace_registration_cannot_reassign_an_established_campaign_to_a_replacement()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        await using ArcanumWebApplicationFactory factory = new();

        using HttpClient client = factory.CreateAuthenticatedClient();

        string original = Directory.CreateDirectory(Path.Combine(factory.TempHome, "original")).FullName;

        (Guid campaignId, string registeredPath) = await RegisterAsync(client, original, registerAsWorkspace: true);

        Guid sessionId = await CreateBoundSessionAsync(client, campaignId);

        string moved = Path.Combine(factory.TempHome, "moved");

        Directory.Move(registeredPath, moved);

        Directory.CreateDirectory(registeredPath);

        using HttpResponseMessage duplicate = await client.PostAsJsonAsync(
            "/api/workspaces",
            new CreateWorkspaceRequest("Registered workspace", registeredPath, WorkspaceType.Campaign),
            ArcanumJsonContext.Default.CreateWorkspaceRequest);

        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

        ContextPreviewRequest inspect = new(
            Prompt: "Inspect the Campaign", WorkingDirectory: moved, SessionId: sessionId, CampaignId: campaignId);

        using HttpResponseMessage inspectMoved = await client.PostAsJsonAsync(
            "/api/intelligence/context/inspect", inspect, ArcanumJsonContext.Default.ContextPreviewRequest);

        Assert.Equal(HttpStatusCode.OK, inspectMoved.StatusCode);
    }

    private static async Task RecordPendingRestoreMarkerAsync(
        ArcanumWebApplicationFactory factory,
        Guid campaignId,
        string path)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();

        ICovenantConnectionSource source = scope.ServiceProvider.GetRequiredService<ICovenantConnectionSource>();

        SqliteConnection connection = await source.GetOpenConnectionAsync(CancellationToken.None);

        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);

        CampaignPathMarkerIntentStore intents = new(
            CovenantSqliteConnectionInitializer.Instance, connection, transaction, TimeProvider.System);

        Result<Guid> prepared = await intents.InsertOrReadRestoreCleanupAsync(
            Guid.NewGuid(), new CovenantDigest(new byte[32]), campaignId, new CovenantDigest(new byte[32]),
            path, priorRevision: 1, CancellationToken.None);

        Assert.True(prepared.IsSuccess);

        await transaction.CommitAsync();
    }

    private static async Task<Guid> CreateBoundSessionAsync(HttpClient client, Guid campaignId)
    {
        using HttpResponseMessage created = await client.PostAsJsonAsync(
            "/api/sessions",
            new CreateSessionRequest(campaignId, "Registered workspace"),
            ArcanumJsonContext.Default.CreateSessionRequest);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        SessionDetailDto session = (await created.Content.ReadFromJsonAsync(
            ArcanumJsonContext.Default.ApiResponseSessionDetailDto))!.Data!;

        Assert.Equal(campaignId, session.CampaignId);

        return session.Id;
    }

    private static async Task<(Guid Id, string Path)> RegisterAsync(
        HttpClient client,
        string directory,
        bool registerAsWorkspace)
    {
        if (registerAsWorkspace)
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync(
                "/api/workspaces",
                new CreateWorkspaceRequest("Registered workspace", directory, WorkspaceType.Campaign),
                ArcanumJsonContext.Default.CreateWorkspaceRequest);

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);

            WorkspaceInfo workspace = (await response.Content.ReadFromJsonAsync(
                ArcanumJsonContext.Default.ApiResponseWorkspaceInfo))!.Data!;

            Assert.True(workspace.Persisted);

            return (Guid.Parse(workspace.Id), workspace.Path);
        }

        using HttpResponseMessage campaignResponse = await client.PostAsJsonAsync(
            "/api/campaigns",
            new RegisterCampaignRequest("Registered Campaign", directory, WorkspaceType.Campaign, null),
            ArcanumJsonContext.Default.RegisterCampaignRequest);

        Assert.Equal(HttpStatusCode.Created, campaignResponse.StatusCode);

        CampaignDto campaign = (await campaignResponse.Content.ReadFromJsonAsync(
            ArcanumJsonContext.Default.ApiResponseCampaignDto))!.Data!;

        return (campaign.Id, campaign.Path);
    }
}
