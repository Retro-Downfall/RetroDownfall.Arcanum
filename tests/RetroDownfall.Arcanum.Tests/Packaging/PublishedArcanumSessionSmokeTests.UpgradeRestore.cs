using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RetroDownfall.Arcanum.Api.Security;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Serialization;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Workspaces;
using RetroDownfall.Arcanum.Infrastructure.Security;
using DiagnosticsProcess = System.Diagnostics.Process;

namespace RetroDownfall.Arcanum.Tests.Packaging;

public sealed partial class PublishedArcanumSessionSmokeTests
{
    private const string BetaNineExecutableVariable = "ARCANUM_BETA9_PUBLISHED_EXECUTABLE";

    private const string BetaNineVersion = "0.1.0-beta.9+eb2d4fc71296e2b703adb84568b86e10ea8e1d2b";

    private const string UpgradeBackupPassphraseVariable = "ARCANUM_PUBLISHED_UPGRADE_BACKUP_PASSPHRASE";

    private const string UpgradeBackupPassphrase = "synthetic package upgrade archive passphrase";

    private const string UpgradeBufferedReply = "memory-unavailable";

    [SkippableFact]
    public async Task Published_beta9_session_and_encrypted_attachment_survive_candidate_upgrade_and_restore()
    {
        string? baseline = global::System.Environment.GetEnvironmentVariable(BetaNineExecutableVariable);

        Skip.If(string.IsNullOrWhiteSpace(baseline), $"Set {BetaNineExecutableVariable} to the extracted beta.9 apphost.");

        string? candidate = global::System.Environment.GetEnvironmentVariable(PublishedExecutableVariable);

        Assert.False(string.IsNullOrWhiteSpace(candidate), $"Set {PublishedExecutableVariable} to the extracted candidate apphost.");

        string betaExecutable = Path.GetFullPath(baseline!);

        string candidateExecutable = Path.GetFullPath(candidate!);

        AssertNativeAotPublish(betaExecutable);

        AssertNativeAotPublish(candidateExecutable);

        string betaDigest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(betaExecutable)));

        string candidateDigest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(candidateExecutable)));

        Assert.NotEqual(betaDigest, candidateDigest);

        PublishedTestProcessIsolation isolation = PublishedTestProcessIsolation.Create("published-upgrade-restore");

        string? masterApiKey = null;

        try
        {
            isolation.Prepare();

            Assert.True(TestCredentialStorePolicy.IsEnabled("Testing", isolation.TestHome, "1", isolation.ProcessTemporaryDirectory));

            DirectoryInfo profile = Directory.CreateDirectory(Path.Combine(isolation.TestHome, ".config", "arcanum"));

            string configurationPath = Path.Combine(profile.FullName, "arcanum.json");

            // Place the archive alongside the synthetic home, outside the profile it backs up.
            string archive = Path.Combine(isolation.ProcessTemporaryDirectory, "beta9.arcbackup");

            await using FakeOpenAiProvider provider = await FakeOpenAiProvider.StartAsync();

            using TcpListener reservation = new(IPAddress.Loopback, 0);

            reservation.Start();

            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;

            Assert.NotEqual(5001, port);

            await WriteConfigurationAsync(configurationPath, isolation.TestHome, port, provider.Endpoint);

            await WriteBetaNineUpgradeConfigurationAsync(configurationPath);

            CliResult betaVersion = await RunPublishedCliAsync(betaExecutable, isolation, string.Empty,
                TimeSpan.FromSeconds(20), "--version");

            Assert.Contains(BetaNineVersion, betaVersion.StandardOutput, StringComparison.Ordinal);

            CliResult candidateVersion = await RunPublishedCliAsync(candidateExecutable, isolation, string.Empty,
                TimeSpan.FromSeconds(20), "--version");

            Assert.DoesNotContain(BetaNineVersion, candidateVersion.StandardOutput, StringComparison.Ordinal);

            reservation.Stop();

            byte[] original = Encoding.UTF8.GetBytes($"package-upgrade-attachment-{Guid.NewGuid():N}");

            UpgradeSessionSnapshot? saved = null;

            masterApiKey = await RunUpgradeHostAsync("beta.9 baseline", betaExecutable, isolation, port, null, async (client, _, cancellationToken) =>
            {
                string root = Directory.CreateDirectory(Path.Combine(isolation.TestHome, "legacy-campaign")).FullName;

                CampaignDto campaign = await CreateUpgradeLegacyCampaignAsync(client, root, cancellationToken);

                Guid sessionId = await CreateUpgradeBoundSessionAsync(client, campaign.Id, cancellationToken);

                // beta.9 stores the Campaign's name and path but cannot resolve that directory
                // to a physical root. A Session-only turn can still produce archival history.
                using HttpResponseMessage unresolved = await InspectUpgradeBoundContextAsync(client, campaign, sessionId, cancellationToken);

                Assert.Equal(HttpStatusCode.Conflict, unresolved.StatusCode);

                ApiResponse<ContextPreviewResult>? refused = await unresolved.Content.ReadFromJsonAsync(
                    ArcanumJsonContext.Default.ApiResponseContextPreviewResult, cancellationToken);

                Assert.Equal(ErrorCodes.Covenant.CampaignBindingConflict, refused?.Error?.Code);

                using HttpResponseMessage turn = await client.PostAsJsonAsync(
                    "api/intelligence/ping",
                    new PingRequest(ExpectedPrompt, Model: ExpectedModel, SessionId: sessionId, UnattendedMode: true, Temperature: 0),
                    ArcanumJsonContext.Default.PingRequest,
                    cancellationToken);

                Assert.Equal(HttpStatusCode.OK, turn.StatusCode);

                PromptResponseDto reply = await ReadDataAsync(turn, ArcanumJsonContext.Default.ApiResponsePromptResponseDto, cancellationToken);

                Assert.Equal(UpgradeBufferedReply, reply.Text);

                ProviderRequest request = await provider.WaitForRequestAsync(cancellationToken);

                Assert.Equal(ExpectedPrompt, request.Prompt);

                Assert.Equal(1, provider.RequestCount);

                Guid[] entries = await ReadUpgradeEntriesAsync(client, sessionId, cancellationToken);

                Guid attachmentId = await UploadUpgradeAttachmentAsync(client, sessionId, "original.txt", original, cancellationToken);

                saved = new UpgradeSessionSnapshot(campaign, sessionId, entries, attachmentId,
                    Convert.ToHexString(SHA256.HashData(original)));

                await AssertUpgradeSnapshotAsync(client, profile, saved, original, cancellationToken);
            });

            UpgradeSessionSnapshot snapshot = Assert.IsType<UpgradeSessionSnapshot>(saved);

            // The credential backend is process-local. Explicitly archive and adopt the synthetic
            // key so this test can authenticate after replacement without using an OS credential.
            using JsonDocument created = await RunUpgradeBackupCommandAsync(betaExecutable, isolation, masterApiKey,
                ["backup", "create", "--scope", "full", "--include", "master-api-key", "--output", archive]);

            Assert.Equal("Complete", created.RootElement.GetProperty("status").GetString());

            Assert.True(File.Exists(archive));

            byte[] archiveBytes = await File.ReadAllBytesAsync(archive);

            Assert.True(archiveBytes.AsSpan().IndexOf(original) < 0, "The encrypted archive contained the fixture attachment in plaintext.");

            using JsonDocument verified = await RunUpgradeBackupCommandAsync(betaExecutable, isolation, masterApiKey,
                ["backup", "verify", archive]);

            Assert.True(verified.RootElement.GetProperty("isValid").GetBoolean());

            Assert.True(verified.RootElement.GetProperty("databaseReadable").GetBoolean());

            Guid postBackupAttachment = Guid.Empty;

            await RunUpgradeHostAsync("candidate upgrade", candidateExecutable, isolation, port, masterApiKey, async (client, _, cancellationToken) =>
            {
                await AssertUpgradeSnapshotAsync(client, profile, snapshot, original, cancellationToken);

                await PromoteUpgradeLegacyCampaignAsync(client, snapshot, cancellationToken);

                // This post-backup version must disappear after restoring the archive.
                postBackupAttachment = await UploadUpgradeAttachmentAsync(client, snapshot.SessionId,
                    "post-backup.txt", "created after the backup"u8.ToArray(), cancellationToken);

                Assert.NotEqual(snapshot.AttachmentId, postBackupAttachment);
            });

            Assert.NotEqual(Guid.Empty, postBackupAttachment);

            using JsonDocument restored = await RunUpgradeBackupCommandAsync(candidateExecutable, isolation, masterApiKey,
                ["backup", "restore", archive, "--conflict-mode", "replace-installation", "--restore-master-api-key"]);

            Assert.Equal("Completed", restored.RootElement.GetProperty("status").GetString());

            string safetyArchive = Assert.IsType<string>(restored.RootElement.GetProperty("safetyBackupPath").GetString());

            Assert.True(File.Exists(safetyArchive));

            using JsonDocument safetyVerification = await RunUpgradeBackupCommandAsync(candidateExecutable, isolation, masterApiKey,
                ["backup", "verify", safetyArchive]);

            Assert.True(safetyVerification.RootElement.GetProperty("isValid").GetBoolean());

            Assert.True(safetyVerification.RootElement.GetProperty("databaseReadable").GetBoolean());

            await RunUpgradeHostAsync("candidate after restore", candidateExecutable, isolation, port, masterApiKey, async (client, _, cancellationToken) =>
            {
                await AssertUpgradeSnapshotAsync(client, profile, snapshot, original, cancellationToken);

                await PromoteUpgradeLegacyCampaignAsync(client, snapshot, cancellationToken);

                using HttpResponseMessage missing = await client.GetAsync(
                    $"api/sessions/{snapshot.SessionId:D}/attachments/{postBackupAttachment:D}/content", cancellationToken);

                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            });

            Assert.Equal(betaDigest, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(betaExecutable))));

            Assert.Equal(candidateDigest, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(candidateExecutable))));
        }
        catch (Exception error)
        {
            throw LocalOllamaQualificationGuards.CreateSanitizedFailure(
                "The published beta.9-to-candidate upgrade or backup/restore journey failed.",
                error, ProviderKey, masterApiKey, UpgradeBackupPassphrase);
        }
        finally
        {
            isolation.Delete();
        }
    }

    private static async Task<CampaignDto> CreateUpgradeLegacyCampaignAsync(
        HttpClient client, string root, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "api/campaigns",
            new RegisterCampaignRequest("Package qualification Campaign", root, WorkspaceType.Campaign, null),
            ArcanumJsonContext.Default.RegisterCampaignRequest,
            cancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        return await ReadDataAsync(response, ArcanumJsonContext.Default.ApiResponseCampaignDto, cancellationToken);
    }

    private static async Task<Guid> CreateUpgradeBoundSessionAsync(HttpClient client, Guid campaignId, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "api/sessions",
            new CreateSessionRequest(campaignId, "Package qualification Session"),
            ArcanumJsonContext.Default.CreateSessionRequest,
            cancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        SessionDetailDto session = await ReadDataAsync(response, ArcanumJsonContext.Default.ApiResponseSessionDetailDto, cancellationToken);

        Assert.Equal(campaignId, session.CampaignId);

        return session.Id;
    }

    private static Task<HttpResponseMessage> InspectUpgradeBoundContextAsync(
        HttpClient client, CampaignDto campaign, Guid sessionId, CancellationToken cancellationToken) =>
        client.PostAsJsonAsync(
            "api/intelligence/context/inspect",
            new ContextPreviewRequest(
                Prompt: "Inspect the Campaign root.",
                Model: ExpectedModel,
                WorkingDirectory: campaign.Path,
                SessionId: sessionId,
                CampaignId: campaign.Id,
                NoRetrieval: true),
            ArcanumJsonContext.Default.ContextPreviewRequest,
            cancellationToken);

    private static async Task PromoteUpgradeLegacyCampaignAsync(
        HttpClient client, UpgradeSessionSnapshot snapshot, CancellationToken cancellationToken)
    {
        CampaignDto campaign = snapshot.Campaign;

        using HttpResponseMessage promoted = await client.PostAsJsonAsync(
            "api/workspaces",
            new CreateWorkspaceRequest(campaign.Name, campaign.Path, campaign.Type),
            ArcanumJsonContext.Default.CreateWorkspaceRequest,
            cancellationToken);

        Assert.Equal(HttpStatusCode.Created, promoted.StatusCode);

        WorkspaceInfo workspace = await ReadDataAsync(promoted, ArcanumJsonContext.Default.ApiResponseWorkspaceInfo, cancellationToken);

        Assert.True(workspace.Persisted);

        Assert.Equal(campaign.Id, Guid.Parse(workspace.Id));

        Assert.Equal(campaign.Path, workspace.Path);

        using HttpResponseMessage preview = await InspectUpgradeBoundContextAsync(client, campaign, snapshot.SessionId, cancellationToken);

        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);

        ContextPreviewResult context = await ReadDataAsync(preview, ArcanumJsonContext.Default.ApiResponseContextPreviewResult, cancellationToken);

        Assert.Equal(ExpectedModel, context.Model);
    }

    private static async Task WriteBetaNineUpgradeConfigurationAsync(string configurationPath)
    {
        string json = await File.ReadAllTextAsync(configurationPath);

        ArcanumConfigurationFile configuration = JsonSerializer.Deserialize(json, ConfigurationJsonContext.Default.ArcanumConfigurationFile)
            ?? throw new InvalidOperationException("The isolated package upgrade configuration was unreadable.");

        configuration.Arcanum.Features.Attachments = true;

        configuration.Arcanum.Features.Covenant = false;

        configuration.Arcanum.Features.AgentMemoryRecall = false;

        JsonNode betaNineProfile = JsonSerializer.SerializeToNode(configuration, ConfigurationJsonContext.Default.ArcanumConfigurationFile)!;

        // beta.9 validates explicit keys before startup, including settings with their default values.
        betaNineProfile["Arcanum"]!["security"]!.AsObject().Remove("unrestrictedMode");

        await File.WriteAllTextAsync(configurationPath, betaNineProfile.ToJsonString());
    }

    private static async Task<string> RunUpgradeHostAsync(
        string phase,
        string executable,
        PublishedTestProcessIsolation isolation,
        int port,
        string? existingKey,
        Func<HttpClient, string, CancellationToken, Task> exercise)
    {
        using DiagnosticsProcess process = DiagnosticsProcess.Start(CreateHostStartInfo(executable, isolation))
            ?? throw new InvalidOperationException("The isolated package upgrade host did not start.");

        await using ProcessOutputCapture output = new(process, ProviderKey);

        using CancellationTokenSource deadline = new(TimeSpan.FromMinutes(2));

        string? key = existingKey;

        try
        {
            using HttpClient client = new()
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
                Timeout = TimeSpan.FromSeconds(30),
            };

            key ??= await output.WaitForReadyAsync(deadline.Token);

            client.DefaultRequestHeaders.Add(ArcanumApiHeaders.ApiKey, key);

            await WaitForUpgradeHostAsync(client, process, isolation, port, deadline.Token);

            await exercise(client, key, deadline.Token);

            using HttpResponseMessage quit = await client.PostAsync("api/server/quit", null, deadline.Token);

            Assert.Equal(HttpStatusCode.Accepted, quit.StatusCode);

            await process.WaitForExitAsync(deadline.Token);

            await output.WaitForCompletionAsync(deadline.Token);

            Assert.Equal(0, process.ExitCode);

            return key;
        }
        catch (Exception error)
        {
            throw LocalOllamaQualificationGuards.CreateSanitizedFailure(
                $"The isolated package upgrade host failed during {phase}." + global::System.Environment.NewLine + output.SafeDiagnostics(key),
                error, ProviderKey, key, UpgradeBackupPassphrase);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);

                await process.WaitForExitAsync().WaitAsync(CliCleanupAttemptBudget);
            }
        }
    }

    private static async Task WaitForUpgradeHostAsync(
        HttpClient client, DiagnosticsProcess process, PublishedTestProcessIsolation isolation, int port, CancellationToken cancellationToken)
    {
        while (!process.HasExited)
        {
            try
            {
                using HttpResponseMessage response = await client.GetAsync("api/meta", cancellationToken);

                // The server may listen before its Grimoire is ready. A failed authentication
                // response, however, means this restart did not preserve the installation key.
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
                {
                    response.EnsureSuccessStatusCode();

                    using JsonDocument payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));

                    JsonElement data = payload.RootElement.GetProperty("data");

                    Assert.True(data.GetProperty("nativeAot").GetBoolean());

                    Assert.False(data.GetProperty("listenAny").GetBoolean());

                    Assert.Equal(port, data.GetProperty("port").GetInt32());

                    Assert.Equal(Path.Combine(isolation.TestHome, ".config", "arcanum"), data.GetProperty("grimoireDirectory").GetString());

                    return;
                }
            }
            catch (HttpRequestException error) when (error.StatusCode is null)
            {
                // A connection can be refused until the child starts its private listener.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }

        throw new InvalidOperationException("The isolated package upgrade host exited before becoming ready.");
    }

    private static async Task<JsonDocument> RunUpgradeBackupCommandAsync(
        string executable, PublishedTestProcessIsolation isolation, string key, string[] arguments)
    {
        ProcessStartInfo start = CreateCliStartInfo(executable, isolation,
            [.. arguments, "--passphrase-env", UpgradeBackupPassphraseVariable, "--yes", "--json", "--no-context"]);

        start.Environment[UpgradeBackupPassphraseVariable] = UpgradeBackupPassphrase;

        DiagnosticsProcess process = DiagnosticsProcess.Start(start)
            ?? throw new InvalidOperationException("The isolated backup command did not start.");

        Task<string> stdout = process.StandardOutput.ReadToEndAsync();

        Task<string> stderr = process.StandardError.ReadToEndAsync();

        int exitCode;

        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));

            exitCode = process.ExitCode;
        }
        finally
        {
            CliProcessCleanupResult cleanup = await CleanupCliProcessAsync(process, stdout, stderr, key);

            Assert.Empty(cleanup.Failures);
        }

        Assert.True(exitCode == 0, LocalOllamaQualificationGuards.Redact(
            $"{arguments[1]} exited {exitCode}.{(global::System.Environment.NewLine)}{await stdout}{(global::System.Environment.NewLine)}{await stderr}",
            ProviderKey, key, UpgradeBackupPassphrase));

        return JsonDocument.Parse(await stdout);
    }

    private static async Task<Guid[]> ReadUpgradeEntriesAsync(HttpClient client, Guid sessionId, CancellationToken cancellationToken)
    {
        using JsonDocument response = await GetUpgradeDataAsync(client, $"api/sessions/{sessionId:D}/entries?limit=10", cancellationToken);

        JsonElement[] entries = response.RootElement.GetProperty("data").EnumerateArray().ToArray();

        Assert.Equal(2, entries.Length);

        Assert.All(entries, entry => Assert.Equal(sessionId, entry.GetProperty("sessionId").GetGuid()));

        Assert.Equal(ExpectedPrompt, Assert.Single(entries, entry => entry.GetProperty("role").GetString() == "user").GetProperty("content").GetString());

        Assert.Equal(UpgradeBufferedReply, Assert.Single(entries, entry => entry.GetProperty("role").GetString() == "assistant").GetProperty("content").GetString());

        return entries.Select(entry => entry.GetProperty("id").GetGuid()).Order().ToArray();
    }

    private static async Task<Guid> UploadUpgradeAttachmentAsync(
        HttpClient client, Guid sessionId, string fileName, byte[] bytes, CancellationToken cancellationToken)
    {
        using MultipartFormDataContent upload = new();

        using ByteArrayContent attachment = new(bytes);

        attachment.Headers.ContentType = new MediaTypeHeaderValue("text/plain");

        upload.Add(attachment, "file", fileName);

        using HttpResponseMessage response = await client.PostAsync($"api/sessions/{sessionId:D}/attachments", upload, cancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));

        Assert.True(json.RootElement.GetProperty("isSuccess").GetBoolean());

        return json.RootElement.GetProperty("data").GetProperty("id").GetGuid();
    }

    private static async Task AssertUpgradeSnapshotAsync(
        HttpClient client, DirectoryInfo profile, UpgradeSessionSnapshot snapshot, byte[] original, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.GetAsync($"api/sessions/{snapshot.SessionId:D}", cancellationToken);

        SessionDetailDto session = await ReadDataAsync(response, ArcanumJsonContext.Default.ApiResponseSessionDetailDto, cancellationToken);

        Assert.Equal(snapshot.SessionId, session.Id);

        Assert.Equal(snapshot.Campaign.Id, session.CampaignId);

        Assert.Equal(snapshot.EntryIds, await ReadUpgradeEntriesAsync(client, snapshot.SessionId, cancellationToken));

        string attachmentRoute = $"api/sessions/{snapshot.SessionId:D}/attachments";

        using JsonDocument attachments = await GetUpgradeDataAsync(client, attachmentRoute, cancellationToken);

        JsonElement attachment = Assert.Single(attachments.RootElement.GetProperty("data").EnumerateArray());

        Assert.Equal(snapshot.AttachmentId, attachment.GetProperty("id").GetGuid());

        string? relativePath = attachment.GetProperty("relativePath").GetString();

        Assert.False(string.IsNullOrEmpty(relativePath));

        string attachmentDirectory = Path.Combine(profile.FullName, "attachments");

        string storedPath = Path.GetFullPath(Path.Combine(attachmentDirectory, relativePath!));

        Assert.StartsWith(attachmentDirectory + Path.DirectorySeparatorChar, storedPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        byte[] envelope = await File.ReadAllBytesAsync(storedPath, cancellationToken);

        Assert.True(envelope.AsSpan().StartsWith("ARCABLOB"u8), "The persisted attachment was not an encrypted blob.");

        Assert.True(envelope.AsSpan().IndexOf(original) < 0, "The persisted attachment contained the fixture bytes in plaintext.");

        byte[] restored = await client.GetByteArrayAsync($"{attachmentRoute}/{snapshot.AttachmentId:D}/content", cancellationToken);

        Assert.Equal(snapshot.AttachmentDigest, Convert.ToHexString(SHA256.HashData(restored)));
    }

    private static async Task<JsonDocument> GetUpgradeDataAsync(HttpClient client, string route, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.GetAsync(route, cancellationToken);

        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(cancellationToken);

        return JsonDocument.Parse(json);
    }

    private sealed record UpgradeSessionSnapshot(CampaignDto Campaign, Guid SessionId, Guid[] EntryIds, Guid AttachmentId, string AttachmentDigest);
}
