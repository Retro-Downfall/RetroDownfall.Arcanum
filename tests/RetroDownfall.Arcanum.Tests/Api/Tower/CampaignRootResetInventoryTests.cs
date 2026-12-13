using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Workspaces;
using RetroDownfall.Arcanum.Infrastructure.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Api.Tower;

[Collection("ApiHost")]
public sealed class CampaignRootResetInventoryTests
{
    [SkippableTheory]
    [InlineData("unchanged")]
    [InlineData("restarted")]
    [InlineData("foreign marker")]
    [InlineData("replacement root")]
    public async Task Ordinary_markerless_registration_is_inventoried_and_revalidated_without_writing_a_marker(string change)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        await using ArcanumWebApplicationFactory factory = new();

        using HttpClient client = factory.CreateAuthenticatedClient();

        string root = Directory.CreateDirectory(Path.Combine(factory.TempHome, "campaign-reset-inventory")).FullName;

        using HttpResponseMessage registered = await client.PostAsJsonAsync(
            "/api/campaigns",
            new RegisterCampaignRequest("Campaign reset inventory", root, WorkspaceType.Campaign, null),
            ArcanumJsonContext.Default.RegisterCampaignRequest);

        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);

        string markerDirectory = Path.Combine(root, ".arcanum");

        string markerPath = Path.Combine(markerDirectory, "campaign-root.marker");

        Assert.False(Directory.Exists(markerDirectory));

        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();

        ICovenantConnectionSource source = scope.ServiceProvider.GetRequiredService<ICovenantConnectionSource>();

        ICampaignPathMarkerLifecycle lifecycle =
            scope.ServiceProvider.GetRequiredService<ICampaignPathMarkerLifecycle>();

        SqliteConnection connection = await source.GetOpenCoreConnectionAsync(CancellationToken.None);

        Result<CampaignPathFullInstallationResetInventory> inventory = await lifecycle.InventoryFullInstallationResetCleanupAsync(
            Guid.NewGuid(), connection, CancellationToken.None);

        Assert.True(inventory.IsSuccess, inventory.IsFailure ? inventory.Error.Message : string.Empty);

        Assert.Empty(inventory.Value.Entries);

        Assert.Single(inventory.Value.AbsentCampaignMarkers!.Value);

        Assert.False(Directory.Exists(markerDirectory));

        if (change == "foreign marker")
        {
            Directory.CreateDirectory(markerDirectory);

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(markerDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            await File.WriteAllTextAsync(markerPath, "unowned marker");
        }
        else if (change == "replacement root")
        {
            Directory.Move(root, Path.Combine(factory.TempHome, "displaced-campaign-reset-inventory"));

            Directory.CreateDirectory(root);
        }

        Result revalidated;

        if (change == "restarted")
        {
            await lifecycle.ReleaseRetainedRootsAsync(inventory.Value.OwnerOperationId);

            await using AsyncServiceScope resumed = factory.Services.CreateAsyncScope();

            ICovenantConnectionSource resumedSource = resumed.ServiceProvider.GetRequiredService<ICovenantConnectionSource>();

            ICampaignPathMarkerLifecycle resumedLifecycle =
                resumed.ServiceProvider.GetRequiredService<ICampaignPathMarkerLifecycle>();

            SqliteConnection resumedConnection = await resumedSource.GetOpenCoreConnectionAsync(CancellationToken.None);

            revalidated = await resumedLifecycle.RevalidateFullInstallationResetMarkerlessRegistrationsAsync(
                inventory.Value, resumedConnection, CancellationToken.None);
        }
        else
        {
            revalidated = await lifecycle.RevalidateFullInstallationResetInventoryAsync(
                inventory.Value, connection, CancellationToken.None);
        }

        if (change is "unchanged" or "restarted")
        {
            Assert.True(revalidated.IsSuccess, revalidated.IsFailure ? revalidated.Error.Message : string.Empty);

            Assert.False(Directory.Exists(markerDirectory));
        }
        else
        {
            Assert.True(revalidated.IsFailure);

            if (change == "foreign marker")
            {
                Assert.Equal("unowned marker", await File.ReadAllTextAsync(markerPath));
            }
        }
    }
}
