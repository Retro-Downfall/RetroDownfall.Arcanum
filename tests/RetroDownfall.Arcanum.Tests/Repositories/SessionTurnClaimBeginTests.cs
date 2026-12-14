using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Covenant;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Backup;
using RetroDownfall.Arcanum.Infrastructure.Data;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Hosting;
using RetroDownfall.Arcanum.Infrastructure.InstallationReset;
using RetroDownfall.Arcanum.Infrastructure.Repositories;
using RetroDownfall.Arcanum.Tests.Covenant;
using RetroDownfall.Arcanum.Tests.Data.Covenant;
using RetroDownfall.Arcanum.Tests.Fixtures;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Repositories;

[Collection("Grimoire")]
public sealed class SessionTurnClaimBeginTests(GrimoireFixture fixture) : IAsyncLifetime
{
    private string _path = string.Empty;

    private ArcanumDbContext _db = null!;

    private GrimoireRepository _repository = null!;

    private readonly CovenantProcessBootIdentity _inputBoot = new();

    private SqliteConnection Connection => (SqliteConnection)_db.Database.GetDbConnection();

    [SkippableTheory]
    [InlineData("pending")]
    [InlineData("begun")]
    [InlineData("begun-retry")]
    [InlineData("committed")]
    [InlineData("discarded")]
    public async Task A_new_turn_after_host_replacement_settles_only_the_old_claim(string previous)
    {
        RequireSqlCipher();

        SessionTurnClaimLease old = await AcquireAsync();

        if (previous != "pending")
        {
            var begun = await BeginAsync(old);

            Assert.True(begun.IsSuccess, begun.Error.Message);
        }

        if (previous is "committed" or "discarded")
        {
            var receipt = await _repository.CommitTurnAsync(new(old.FutureAssistantEntryId,
                old.Claim.SessionId, previous == "committed" ? AssistantFinalizationOutcome.Committed : AssistantFinalizationOutcome.Discarded,
                previous == "committed" ? "existing saved answer" : string.Empty, old.Claim.RequestDigest,
                ContentSensitivity.None, GenerationProvenance.CreateExact([])), default);

            Assert.True(receipt.IsSuccess, receipt.Error.Message);
        }

        if (previous is "begun" or "begun-retry")
        {
            // A pre-invocation-ledger transcript may already have later tool entries.
            await _repository.AppendToolInteractionAsync(old.Claim.SessionId, "read_file", "{}", "existing tool result", "test-model");

            Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM session_tool_invocations;"));
        }

        string existingEntries = await ReadHistoryAsync();

        long existingCount = await ScalarAsync("SELECT COUNT(*) FROM Entries;");

        var input = (await _repository.ReadClaimInputAsync(old.Claim.SessionId, default)).Value;

        SessionTurnRequestIdentity next = Identity(old.Claim) with
        {
            ClientTurnId = Guid.NewGuid(), RequestDigest = Digest(7),
            PreRequestHistoryRevision = input.HistoryRevision, PreRequestHistoryWatermarkUtc = input.HistoryWatermarkUtc,
            InputSensitivityRevision = input.SensitivityRevision,
        };

        Guid newBoot = Guid.NewGuid();

        using ArcanumMaintenanceLock held = AcquireInstallationLock();

        SessionTurnClaimStore restarted = HostedClaimStore(newBoot, held);

        if (previous == "begun-retry")
        {
            var interrupted = await restarted.AcquireAsync(Identity(old.Claim), default);

            Assert.True(interrupted.IsSuccess, interrupted.Error.Message);

            Assert.Equal(SessionTurnClaimDisposition.Replayed, interrupted.Value.Disposition);

            Assert.Equal(SessionTurnClaimState.RestoredInterrupted, interrupted.Value.Claim.State);
        }

        var continued = await restarted.AcquireAsync(next, default);

        Assert.True(continued.IsSuccess, $"{continued.Error.Code}: {continued.Error.Message}");

        Assert.Equal(SessionTurnClaimDisposition.Created, continued.Value.Disposition);

        Assert.Equal(newBoot, continued.Value.OwnerBootId);

        Assert.NotEqual(old.Claim.ClaimId, continued.Value.Claim.ClaimId);

        var priorRetry = await restarted.AcquireAsync(Identity(old.Claim), default);

        Assert.True(priorRetry.IsSuccess, priorRetry.Error.Message);

        Assert.Equal(SessionTurnClaimDisposition.Replayed, priorRetry.Value.Disposition);

        Assert.Equal(old.FutureAssistantEntryId, priorRetry.Value.FutureAssistantEntryId);

        Assert.Null(priorRetry.Value.ExecutorId);

        Assert.Null(priorRetry.Value.LeaseDeadlineUtc);

        Assert.Equal(previous switch
        {
            "committed" => SessionTurnClaimState.Committed,
            "discarded" => SessionTurnClaimState.Discarded,
            _ => SessionTurnClaimState.RestoredInterrupted,
        }, priorRetry.Value.Claim.State);

        if (previous == "committed")
            Assert.Equal("existing saved answer", (await _repository.ReadCleanCommittedReplyAsync(priorRetry.Value, default)).Value.Content);

        if (priorRetry.Value.Claim.State == SessionTurnClaimState.RestoredInterrupted)
            Assert.Equal(ErrorCodes.Hub.SessionTurnRestoredInterrupted, priorRetry.Value.Claim.Outcome?.TerminalErrorCode);

        Assert.Equal(existingEntries, await ReadHistoryAsync());

        Assert.Equal(2, await ScalarAsync("SELECT ClaimCount FROM installation_turn_quota_state;"));

        Assert.Equal(1, await ScalarAsync("SELECT ReservedFinalizationCount FROM installation_turn_quota_state;"));

        Assert.Equal(previous == "pending" ? 0 : 1, await ScalarAsync("SELECT ConsumedFinalizationCount FROM installation_turn_quota_state;"));

        var started = await BeginAsync(continued.Value);

        Assert.True(started.IsSuccess, started.Error.Message);

        Assert.Equal(existingCount + 2, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));

        Assert.Equal(existingEntries, await ReadHistoryAsync(input.HistoryRevision));
    }

    [SkippableTheory]
    [InlineData("same-boot")]
    [InlineData("no-host-lock")]
    [InlineData("different-installation")]
    [InlineData("different-restore-epoch")]
    public async Task A_competing_turn_cannot_retire_an_unproven_prior_owner(string circumstance)
    {
        RequireSqlCipher();

        SessionTurnClaimLease old = await AcquireAsync();

        await ExecuteAsync("UPDATE session_turn_claims SET LeaseDeadlineUtc='2000-01-01T00:00:00.0000000+00:00';");

        Guid newBoot = circumstance == "same-boot" ? old.OwnerBootId!.Value : Guid.NewGuid();

        using ArcanumMaintenanceLock? held = circumstance == "no-host-lock" ? null : AcquireInstallationLock();

        SessionTurnClaimStore store = HostedClaimStore(newBoot, held);

        SessionTurnRequestIdentity next = Identity(old.Claim) with
        {
            ClientTurnId = Guid.NewGuid(),
            OriginInstallationId = circumstance == "different-installation" ? Guid.NewGuid() : old.Claim.OriginInstallationId,
            OriginRestoreEpoch = circumstance == "different-restore-epoch" ? 1 : old.Claim.OriginRestoreEpoch,
        };

        var refused = await store.AcquireAsync(next, default);

        Assert.Equal(ErrorCodes.Hub.SessionTurnBusy, refused.Error.Code);

        Assert.Equal(SessionTurnClaimState.PendingMaintenance, (await store.FindAsync(old.Claim.OriginInstallationId, old.Claim.ClientTurnId, default)).Value!.State);

        Assert.Equal(1, await ScalarAsync("SELECT ClaimCount FROM installation_turn_quota_state;"));

        Assert.Equal(1, await ScalarAsync("SELECT ReservedFinalizationCount FROM installation_turn_quota_state;"));
    }

    [SkippableFact]
    public async Task Retiring_a_prior_boot_keeps_unresolved_tool_evidence_and_its_recovery_checkpoint()
    {
        RequireSqlCipher();

        SessionTurnClaimLease old = await AcquireAsync();

        Assert.True((await BeginAsync(old)).IsSuccess);

        var connectionFactory = FixtureOrdinaryConnectionFactory.For(_db);

        SqliteToolInvocationStore tools = new(connectionFactory, TimeProvider.System);

        var key = ToolInvocationKey.Capture(old.Claim.SessionId, old.FutureAssistantEntryId,
            new(old.FutureAssistantEntryId.ToString("D"), "previous-workspace-call", 1, 0, "apply_patch"), "{}");

        Assert.True((await tools.PrepareAsync(key, old, default)).IsSuccess);

        Assert.True((await tools.AdmitAsync(key, old, default)).Value.MayDispatch);

        var outstanding = await tools.ReadAsync(key.SessionId, key.Receipt.Id, default);

        Assert.Equal(ToolInvocationState.Dispatched, outstanding.Value!.State);

        SessionRecoveryCheckpointStore checkpoints = new(connectionFactory, TimeProvider.System);

        var checkpoint = new SessionRecoveryCheckpointRecord(Guid.NewGuid(), old.Claim.SessionId,
            old.FutureAssistantEntryId, old.Claim.ClaimId, SessionRecoveryKind.ReconciliationRequired,
            new("provider", "model", Digest(5), null, null, null), null, key.Receipt.Id, null, null);

        Assert.Equal(checkpoint, (await checkpoints.SaveAsync(old, checkpoint, default)).Value);

        var input = (await _repository.ReadClaimInputAsync(old.Claim.SessionId, default)).Value;

        using ArcanumMaintenanceLock held = AcquireInstallationLock();

        var restarted = HostedClaimStore(Guid.NewGuid(), held);

        var next = await restarted.AcquireAsync(Identity(old.Claim) with
        {
            ClientTurnId = Guid.NewGuid(), RequestDigest = Digest(9),
            PreRequestHistoryRevision = input.HistoryRevision, PreRequestHistoryWatermarkUtc = input.HistoryWatermarkUtc,
        }, default);

        Assert.True(next.IsSuccess, next.Error.Message);

        Assert.Equal(outstanding.Value, (await tools.ReadAsync(key.SessionId, key.Receipt.Id, default)).Value);

        Assert.False((await tools.AdmitAsync(key, old, default)).IsSuccess);

        Assert.Equal(checkpoint, (await checkpoints.FindAsync(checkpoint.SessionId, checkpoint.Id, default)).Value);

        var blocked = await BeginAsync(next.Value with { RecoveryCheckpointId = checkpoint.Id });

        Assert.Equal(ErrorCodes.Hub.SessionRecoveryConflict, blocked.Error.Code);

        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));

        Assert.Equal(checkpoint, (await checkpoints.FindAsync(checkpoint.SessionId, checkpoint.Id, default)).Value);
    }

    private ArcanumMaintenanceLock AcquireInstallationLock() => Assert.IsType<ArcanumMaintenanceLock>(
        ArcanumMaintenanceLock.TryAcquire(Path.GetDirectoryName(_path)!));

    private SessionTurnClaimStore HostedClaimStore(Guid boot, ArcanumMaintenanceLock? held)
    {
        string directory = Path.GetDirectoryName(_path)!;

        InstallationResetMaintenanceLockAccessor ownership = new();

        if (held is not null) ownership.AttachHostLock(held, directory);

        return new(new FixedCovenantConnectionSource(Connection), new CovenantQuotaGuard(), boot,
            candidate => ReferenceEquals(candidate, Connection) && ownership.BorrowHeldLock(directory).IsSuccess);
    }

    private async Task<string> ReadHistoryAsync(long through = long.MaxValue)
    {
        await using SqliteCommand command = Connection.CreateCommand();

        command.CommandText = """
            SELECT json_group_array(json_array(Id,SessionId,Sequence,Role,Content,ModelUsed,CreatedAt,ToolCallId,ToolName,ToolArguments,IsPinned))
            FROM (SELECT * FROM Entries WHERE Sequence <= $through ORDER BY Sequence);
            """;

        command.Parameters.AddWithValue("$through", through);

        return (string)(await command.ExecuteScalarAsync())!;
    }

    public Task InitializeAsync()
    {
        _path = fixture.CopyDatabase();

        _db = fixture.CreateContext(_path);

        _repository = new GrimoireRepository(_db, new NoOpSessionAttachmentStore(), NullLogger<GrimoireRepository>.Instance,
            new TestOptionsSnapshot<ArcanumSettings>(new ArcanumSettings()), null, null,
            FixtureOrdinaryConnectionFactory.For(_db), FixtureLabeledArtifactGuard.For(_db), memoryDelegation: null, inputBoot: _inputBoot);

        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();

        File.Delete(_path);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accepted_work_input_is_consumed_with_the_exact_ordered_user_entry(bool claimed)
    {
        RequireSqlCipher();

        SessionTurnClaimLease? lease = claimed ? await AcquireAsync() : null;

        Guid session = lease?.Claim.SessionId ?? await CreateSessionAsync();

        SessionInputStore store = new(FixtureOrdinaryConnectionFactory.For(_db), _inputBoot);

        SessionInputTarget target = new(Guid.NewGuid(), session);

        string prompt = "  hello from the inbox  ";

        SessionInputPayload payload = new(new PingRequest(prompt, SessionId: session), []);

        Guid first = Guid.NewGuid();

        Guid second = Guid.NewGuid();

        Assert.True((await store.AcceptAsync(target, first, Digest(11), payload, default)).IsSuccess);

        Assert.True((await store.AcceptAsync(target, second, Digest(12), payload, default)).IsSuccess);

        Guid attempt = Guid.NewGuid();

        ValueTask<Result<AssistantReplyBeginReceipt>> BeginInputAsync(Guid messageId, string text)
        {
            SessionInputConsumption input = new(target.WorkId, messageId, attempt);

            return lease is null
                ? _repository.BeginAssistantReplyFromInputAsync(session, CanonicalCampaignContext.GlobalOnly, text, "model", input, default)
                : _repository.BeginClaimedAssistantReplyAsync(lease with { InputConsumption = input }, CanonicalCampaignContext.GlobalOnly,
                    text, "model", default);
        }

        Assert.Equal(ErrorCodes.Hub.InferenceWorkInputConflict, (await BeginInputAsync(second, prompt)).Error.Code);

        Assert.Equal(ErrorCodes.Hub.InferenceWorkInputConflict, (await BeginInputAsync(first, "different text")).Error.Code);

        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));

        Result<AssistantReplyBeginReceipt> begun = await BeginInputAsync(first, prompt);

        Assert.True(begun.IsSuccess, begun.Error.Message);

        StoredSessionInput consumed = (await store.FindAsync(target.WorkId, first, default)).Value!;

        Assert.Equal(InferenceWorkMessageStates.Consumed, consumed.Receipt.State);

        Assert.Equal(begun.Value.UserEntryId, consumed.Receipt.UserEntryId);

        Assert.Equal(attempt, consumed.Receipt.AttemptId);

        Assert.Null(consumed.Payload);

        Assert.Equal(prompt, await TextAsync("SELECT Content FROM Entries WHERE Role = 1;"));

        Assert.Equal(InferenceWorkMessageStates.Pending, (await store.ReadStatusAsync(target.WorkId, second, default)).Value!.State);

        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));
    }

    [SkippableFact]
    public async Task Cancellation_after_the_durable_receipt_does_not_reverse_the_saved_reply()
    {
        RequireSqlCipher();
        SessionTurnClaimLease live = await AcquireAsync();
        SessionTurnClaimStore claims = new(new FixedCovenantConnectionSource(Connection), new CovenantQuotaGuard(), live.OwnerBootId!.Value);
        using CancellationTokenSource cancellation = new();
        CancelAfterCommit committer = new(_repository, cancellation);
        using GrimoireTurnWriter writer = new(_repository, _repository,
            new SessionEventHub(NullLogger<SessionEventHub>.Instance), NullLogger<GrimoireTurnWriter>.Instance,
            turnCommitter: committer, claimedBeginStore: _repository, claims: claims);
        var handle = (await writer.BeginStreamedAssistantReplyAsync(new("hello", SessionId: live.Claim.SessionId),
            InvocationContexts.AttendedGlobalOnlySession(), "hello", "model", default, live)).Value;
        Assert.True(await writer.TryFinalizeStreamedAssistantEntryAsync(
            handle, "paid committed answer", "model", cancellation.Token));
        Assert.True(handle.IsFinalized);
        await writer.TryResolveInterruptedOnStreamExitAsync(handle, "incorrect partial answer");
        Assert.Equal("paid committed answer", await TextAsync("SELECT Content FROM Entries WHERE Role = 2;"));
        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM assistant_entry_finalizations;"));
        Assert.Equal(1, committer.Commits);
    }

    private sealed class CancelAfterCommit(IGrimoireTurnCommitter repository, CancellationTokenSource cancellation) : IGrimoireTurnCommitter
    {
        public int Commits { get; private set; }
        public async Task<Result<TurnCommitReceipt>> CommitTurnAsync(TurnCommitRequest request, CancellationToken cancellationToken)
        {
            Commits++;
            var committed = await repository.CommitTurnAsync(request, cancellationToken);
            Assert.True(committed.IsSuccess, committed.Error.Message);
            cancellation.Cancel();
            return committed;
        }
    }

    [SkippableTheory]
    [InlineData("refusal")]
    [InlineData("exception")]
    [InlineData("success")]
    [InlineData("storage")]
    public async Task A_durable_claimed_reply_remains_saved_when_settlement_fails_and_exact_retry_replays(string settlement)
    {
        RequireSqlCipher();
        SessionTurnClaimLease live = await AcquireAsync();
        SessionTurnClaimStore store = new(new FixedCovenantConnectionSource(Connection), new CovenantQuotaGuard(), live.OwnerBootId!.Value);
        FailedSettlement claims = new(store, settlement);
        TestCapturingLogger<GrimoireTurnWriter> logger = new();
        using GrimoireTurnWriter writer = new(_repository, _repository,
            new SessionEventHub(NullLogger<SessionEventHub>.Instance), logger,
            turnCommitter: _repository, claimedBeginStore: _repository, claims: claims);
        GrimoireTurnWriter.TurnHandle handle = (await writer.BeginBufferedAssistantReplyAsync(
            new("private prompt", SessionId: live.Claim.SessionId), InvocationContexts.AttendedGlobalOnlySession(),
            "private prompt", "private-model-canary", default, live)).Value;

        if (settlement == "storage") await ExecuteAsync("CREATE TRIGGER fail_commit_claim BEFORE UPDATE ON session_turn_claims WHEN NEW.StateCode=3 BEGIN SELECT RAISE(ABORT,'private storage fault'); END;");
        bool saved = await writer.TryFinalizeBufferedAssistantEntryAsync(handle, "paid durable answer", "private-model-canary", default);
        Assert.Equal("paid durable answer", await TextAsync("SELECT Content FROM Entries WHERE Role = 2;"));
        Assert.Equal(1, await ScalarAsync("SELECT OutcomeCode FROM assistant_entry_finalizations;"));
        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));
        Assert.Equal(settlement == "success" ? 3 : 2, await ScalarAsync("SELECT StateCode FROM session_turn_claims;"));
        Assert.True(saved);
        Assert.True(handle.IsFinalized);
        Assert.Equal(1, claims.Attempts);
        await writer.TryResolveInterruptedOnStreamExitAsync(handle, "partial wrong replacement");
        Assert.Equal("paid durable answer", await TextAsync("SELECT Content FROM Entries WHERE Role = 2;"));

        SessionTurnRequestIdentity identity = new(live.Claim.OriginInstallationId, live.Claim.OriginRestoreEpoch,
            live.Claim.ClientTurnId, live.Claim.SessionId, live.Claim.Surface, live.Claim.RequestDigest,
            live.Claim.DependencyDigest, live.Claim.PreRequestHistoryWatermarkUtc, live.Claim.PreRequestHistoryRevision,
            live.Claim.InputSensitivityRevision);
        if (settlement == "storage") await ExecuteAsync("DROP TRIGGER fail_commit_claim;");
        Result<SessionTurnClaimLease> retry = await store.AcquireAsync(identity, default);
        Assert.True(retry.IsSuccess, retry.Error.Message);
        Assert.Equal(SessionTurnClaimDisposition.Replayed, retry.Value.Disposition);
        Assert.False(retry.Value.IsExecutable);
        Assert.Equal(SessionTurnClaimState.Committed, retry.Value.Claim.State);
        Assert.Equal(live.FutureAssistantEntryId, retry.Value.FutureAssistantEntryId);
        Assert.Equal("paid durable answer", (await _repository.ReadCleanCommittedReplyAsync(retry.Value, default)).Value.Content);
        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM assistant_entry_finalizations;"));
        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));
        if (settlement != "success")
        {
            TestLogEntry warning = Assert.Single(logger.Entries, entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
            Assert.Contains(live.Claim.SessionId.ToString(), warning.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(live.FutureAssistantEntryId.ToString(), warning.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(settlement == "refusal" ? ErrorCodes.Covenant.Unavailable : ErrorCodes.Hub.Error, warning.Message);
            Assert.Null(warning.Exception);
            Assert.DoesNotContain("private", warning.Message, StringComparison.Ordinal);
        }
    }

    private sealed class FailedSettlement(SessionTurnClaimStore store, string mode) : ISessionTurnClaimCoordinator
    {
        public int Attempts { get; private set; }
        public ValueTask<Result<SessionTurnClaimLease>> AcquireAsync(SessionTurnRequestIdentity request, CancellationToken cancellationToken) => store.AcquireAsync(request, cancellationToken);
        public ValueTask<Result<SessionTurnClaim>> MarkBegunAsync(SessionTurnClaimLease lease, AssistantReplyBeginReceipt begin, CancellationToken cancellationToken) => store.MarkBegunAsync(lease, begin, cancellationToken);
        public ValueTask<Result<SessionTurnClaim>> CompleteAsync(SessionTurnClaimLease lease, SessionTurnClaimOutcome outcome, CancellationToken cancellationToken)
        {
            Attempts++;
            Assert.False(cancellationToken.CanBeCanceled);
            if (mode == "exception") throw new IOException("private exception path and content");
            return mode == "refusal"
                ? ValueTask.FromResult(Result<SessionTurnClaim>.Failure(new(ErrorCodes.Covenant.Unavailable, "private refusal content")))
                : store.CompleteAsync(lease, outcome, cancellationToken);
        }
    }

    [SkippableFact]
    public async Task Protected_tool_pair_commits_text_labels_and_exact_running_claim_revision_atomically()
    {
        RequireSqlCipher();
        var lease = await AcquireAsync();
        Assert.True((await BeginAsync(lease)).IsSuccess);
        var provenance = GenerationProvenance.CreateExact([Guid.NewGuid()]);
        var sensitivity = ProviderCallSensitivities.Create(ContentSensitivity.CovenantDerived, provenance);
        var saved = await ((IGrimoireTurnCommitter)_repository).AppendProtectedToolInteractionAsync(
            new(lease, "delegate_task", "task", "protected summary", "model", sensitivity), default);
        Assert.True(saved.IsSuccess, saved.Error.Message);
        Assert.Equal(4, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));
        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM artifact_sensitivity;"));
        Assert.Equal(2, await ScalarAsync("SELECT TaintedArtifactCount FROM session_sensitivity_state;"));
        Assert.Equal(await ScalarAsync("SELECT Revision FROM session_sensitivity_state;"),
            await ScalarAsync("SELECT ExpectedCurrentSensitivityRevision FROM session_turn_claims;"));
        Assert.Equal(2, await ScalarAsync("SELECT StateCode FROM session_turn_claims;"));
        var finalized = await _repository.CommitTurnAsync(new TurnCommitRequest(lease.FutureAssistantEntryId,
            lease.Claim.SessionId, AssistantFinalizationOutcome.Committed, "protected answer", lease.Claim.RequestDigest,
            sensitivity.Level, sensitivity.Provenance), default);
        Assert.True(finalized.IsSuccess, finalized.Error.Message);
        var claims = new SessionTurnClaimStore(new FixedCovenantConnectionSource(Connection), new CovenantQuotaGuard(), lease.OwnerBootId!.Value);
        Assert.True((await claims.CompleteAsync(lease, SessionTurnClaimOutcome.Committed(), default)).IsSuccess);
    }

    [SkippableFact]
    public async Task Failed_second_tool_label_rolls_back_both_entries_labels_projection_and_claim()
    {
        RequireSqlCipher();
        var lease = await AcquireAsync();
        Assert.True((await BeginAsync(lease)).IsSuccess);
        await ExecuteAsync("CREATE TRIGGER fail_second_tool_label BEFORE INSERT ON artifact_sensitivity WHEN (SELECT COUNT(*) FROM artifact_sensitivity)=1 BEGIN SELECT RAISE(ABORT,'test label failure'); END;");
        var sensitivity = ProviderCallSensitivities.Create(ContentSensitivity.CovenantDerived, GenerationProvenance.CreateExact([Guid.NewGuid()]));
        var saved = await ((IGrimoireTurnCommitter)_repository).AppendProtectedToolInteractionAsync(
            new(lease, "delegate_task", "task", "protected summary", "model", sensitivity), default);
        Assert.True(saved.IsFailure);
        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));
        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM artifact_sensitivity;"));
        Assert.Equal(0, await ScalarAsync("SELECT COALESCE(SUM(TaintedArtifactCount),0) FROM session_sensitivity_state;"));
        Assert.Equal(0, await ScalarAsync("SELECT ExpectedCurrentSensitivityRevision FROM session_turn_claims;"));
        Assert.Equal(2, await ScalarAsync("SELECT StateCode FROM session_turn_claims;"));
    }

    [SkippableFact]
    public async Task Protected_tool_pair_refuses_stale_executor_without_content_or_label_writes()
    {
        RequireSqlCipher();
        var lease = await AcquireAsync();
        Assert.True((await BeginAsync(lease)).IsSuccess);
        var sensitivity = ProviderCallSensitivities.Create(ContentSensitivity.CovenantDerived, GenerationProvenance.CreateExact([Guid.NewGuid()]));
        var saved = await ((IGrimoireTurnCommitter)_repository).AppendProtectedToolInteractionAsync(
            new(lease with { ExecutorId = Guid.NewGuid() }, "delegate_task", "task", "secret", "model", sensitivity), default);
        Assert.True(saved.IsFailure);
        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));
        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM artifact_sensitivity;"));
    }

    [SkippableFact]
    public async Task Claim_input_is_a_content_free_sequence_and_sensitivity_snapshot()
    {
        RequireSqlCipher();

        Guid session = await CreateSessionAsync();

        await ExecuteAsync($"INSERT INTO Entries(Id,SessionId,Role,Content,ModelUsed,CreatedAt,Sequence) VALUES('{Guid.NewGuid().ToString("D").ToUpperInvariant()}','{session.ToString("D").ToUpperInvariant()}',1,'private payload','','2026-10-01T00:00:00.0000000+00:00',7);");

        Result<SessionTurnClaimInputSnapshot> read = await _repository.ReadClaimInputAsync(session, CancellationToken.None);

        Assert.True(read.IsSuccess, read.Error.Message);

        Assert.Equal(7, read.Value.HistoryRevision);

        Assert.Equal(DateTimeOffset.Parse("2026-10-01T00:00:00Z"), read.Value.HistoryWatermarkUtc);

        Assert.Equal(0, read.Value.SensitivityRevision);
    }

    [SkippableFact]
    public async Task A_live_claim_consumes_its_reserved_identity_and_creates_both_entries_atomically()
    {
        RequireSqlCipher();

        SessionTurnClaimLease lease = await AcquireAsync();

        Result<AssistantReplyBeginReceipt> begin = await BeginAsync(lease);

        Assert.True(begin.IsSuccess, begin.Error.Message);

        Assert.Equal(lease.FutureAssistantEntryId, begin.Value.AssistantEntryId);

        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));

        Assert.Equal(2, await ScalarAsync("SELECT StateCode FROM session_turn_claims;"));

        Assert.Equal(2, await ScalarAsync("SELECT StateCode FROM assistant_finalization_capacity_reservations;"));

        Assert.Equal(0, await ScalarAsync("SELECT ReservedFinalizationCount FROM installation_turn_quota_state;"));

        Assert.Equal(1, await ScalarAsync("SELECT ConsumedFinalizationCount FROM installation_turn_quota_state;"));

        await using SqliteCommand read = Connection.CreateCommand();

        read.CommandText = "SELECT UserEntryId,AssistantEntryId FROM session_turn_claims;";

        await using SqliteDataReader row = await read.ExecuteReaderAsync();

        Assert.True(await row.ReadAsync());

        Assert.Equal(begin.Value.UserEntryId, Guid.Parse(row.GetString(0)));

        Assert.Equal(begin.Value.AssistantEntryId, Guid.Parse(row.GetString(1)));
    }

    [SkippableTheory]
    [InlineData("LeaseDeadlineUtc = '2000-01-01T00:00:00.0000000+00:00'")]
    [InlineData("ExecutorId = 'C40B9B5E-F510-4690-968D-99997635EF58'")]
    [InlineData("OwnerBootId = 'C40B9B5E-F510-4690-968D-99997635EF58'")]
    public async Task A_stale_claim_writes_no_entries_and_does_not_consume_capacity(string mutation)
    {
        RequireSqlCipher();

        SessionTurnClaimLease lease = await AcquireAsync();

        await ExecuteAsync("UPDATE session_turn_claims SET " + mutation + ";");

        Result<AssistantReplyBeginReceipt> begin = await BeginAsync(lease);

        Assert.True(begin.IsFailure);

        Assert.Equal(ErrorCodes.Covenant.StaleSnapshot, begin.Error.Code);

        await AssertUnbegunAsync();
    }

    [SkippableFact]
    public async Task Changed_history_after_acquisition_writes_no_placeholder()
    {
        RequireSqlCipher();

        SessionTurnClaimLease lease = await AcquireAsync();

        await ExecuteAsync($"INSERT INTO Entries(Id,SessionId,Role,Content,ModelUsed,CreatedAt,Sequence) VALUES('{Guid.NewGuid().ToString("D").ToUpperInvariant()}','{lease.Claim.SessionId.ToString("D").ToUpperInvariant()}',1,'intervening','','2026-10-01T00:00:00.0000000+00:00',1);");

        Result<AssistantReplyBeginReceipt> begin = await BeginAsync(lease);

        Assert.True(begin.IsFailure);

        Assert.Equal(ErrorCodes.Covenant.StaleSnapshot, begin.Error.Code);

        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));

        Assert.Equal(1, await ScalarAsync("SELECT StateCode FROM assistant_finalization_capacity_reservations;"));
    }

    [SkippableFact]
    public async Task Begin_checks_the_persisted_expected_sensitivity_revision_after_maintenance()
    {
        RequireSqlCipher();

        SessionTurnClaimLease lease = await AcquireAsync();

        await SetSensitivityAsync(lease.Claim.SessionId, 2);

        await ExecuteAsync("UPDATE session_turn_claims SET ExpectedCurrentSensitivityRevision = 2;");

        Result<AssistantReplyBeginReceipt> begin = await BeginAsync(lease);

        Assert.True(begin.IsSuccess, begin.Error.Message);

        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));
    }

    [SkippableFact]
    public async Task An_unacknowledged_sensitivity_change_writes_no_entries()
    {
        RequireSqlCipher();

        SessionTurnClaimLease lease = await AcquireAsync();

        await SetSensitivityAsync(lease.Claim.SessionId, 1);

        Result<AssistantReplyBeginReceipt> begin = await BeginAsync(lease);

        Assert.True(begin.IsFailure);

        Assert.Equal(ErrorCodes.Covenant.StaleSnapshot, begin.Error.Code);

        await AssertUnbegunAsync();
    }

    [SkippableFact]
    public async Task A_forged_frozen_request_cannot_consume_the_real_claim()
    {
        RequireSqlCipher();

        SessionTurnClaimLease lease = await AcquireAsync();

        Result<AssistantReplyBeginReceipt> begin = await BeginAsync(lease with { Claim = lease.Claim with { RequestDigest = Digest(9) } });

        Assert.True(begin.IsFailure);

        Assert.Equal(ErrorCodes.Covenant.StaleSnapshot, begin.Error.Code);

        await AssertUnbegunAsync();
    }

    [SkippableFact]
    public async Task Failure_recording_begun_rolls_back_entries_and_capacity_consumption()
    {
        RequireSqlCipher();

        SessionTurnClaimLease lease = await AcquireAsync();

        await ExecuteAsync("CREATE TRIGGER fail_claim_begin BEFORE UPDATE ON session_turn_claims WHEN NEW.StateCode=2 BEGIN SELECT RAISE(ABORT,'test begin write failure'); END;");

        Result<AssistantReplyBeginReceipt> begin = await BeginAsync(lease);

        Assert.True(begin.IsFailure);

        await AssertUnbegunAsync();
    }

    [SkippableFact]
    public async Task Claimed_begin_and_commit_share_one_consumed_public_reservation()
    {
        RequireSqlCipher();

        SessionTurnClaimLease lease = await AcquireAsync();

        Result<AssistantReplyBeginReceipt> begin = await BeginAsync(lease);

        Assert.True(begin.IsSuccess, begin.Error.Message);

        Result<TurnCommitReceipt> committed = await _repository.CommitTurnAsync(new TurnCommitRequest(
            begin.Value.AssistantEntryId, begin.Value.SessionId, AssistantFinalizationOutcome.Committed,
            "the answer", lease.Claim.RequestDigest, ContentSensitivity.None, GenerationProvenance.CreateExact([])), CancellationToken.None);

        Assert.True(committed.IsSuccess, committed.Error.Message);

        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM assistant_finalization_capacity_reservations;"));

        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM assistant_entry_finalizations;"));

        Assert.Equal(1, await ScalarAsync("SELECT OriginCode FROM assistant_finalization_capacity_reservations;"));

        Assert.Equal(1, await ScalarAsync("SELECT ConsumedFinalizationCount FROM installation_turn_quota_state;"));
    }

    [SkippableTheory]
    [InlineData("the original answer")]
    [InlineData("")]
    public async Task A_clean_committed_claim_replays_its_authoritative_reply_including_a_valid_empty_answer(string content)
    {
        RequireSqlCipher();

        SessionTurnClaimLease terminal = await CommitClaimAsync(content);

        Result<GrimoireEntryDto> replay = await _repository.ReadCleanCommittedReplyAsync(terminal, CancellationToken.None);

        Assert.True(replay.IsSuccess, replay.Error.Message);

        Assert.Equal(terminal.FutureAssistantEntryId, replay.Value.Id);

        Assert.Equal(content, replay.Value.Content);

        Assert.Equal("test-model", replay.Value.ModelUsed);
    }

    [SkippableFact]
    public async Task A_retained_partial_reply_replays_its_interruption_after_a_new_boot_without_a_second_turn()
    {
        RequireSqlCipher();

        SessionTurnClaimLease live = await AcquireAsync();

        SessionTurnClaimStore claims = new(new FixedCovenantConnectionSource(Connection), new CovenantQuotaGuard(), live.OwnerBootId!.Value);

        using GrimoireTurnWriter writer = CreateClaimedWriter(claims);

        Result<GrimoireTurnWriter.TurnHandle> begun = await writer.BeginStreamedAssistantReplyAsync(
            new("hello", SessionId: live.Claim.SessionId), InvocationContexts.AttendedGlobalOnlySession(), "hello", "test-model",
            CancellationToken.None, live);

        Assert.True(begun.IsSuccess, begun.Error.Message);

        GrimoireTurnWriter.TurnHandle handle = begun.Value;

        Assert.True(await writer.ResolveInterruptedAndMarkFinalizedAsync(handle, "paid partial answer", CancellationToken.None));

        Assert.Equal("paid partial answer", await TextAsync("SELECT Content FROM Entries WHERE Role = 2;"));

        Assert.Equal(1, await ScalarAsync("SELECT OutcomeCode FROM assistant_entry_finalizations;"));

        SessionTurnClaimStore restarted = new(new FixedCovenantConnectionSource(Connection), new CovenantQuotaGuard(), Guid.NewGuid());

        Result<SessionTurnClaimLease> retry = await restarted.AcquireAsync(Identity(live.Claim), CancellationToken.None);

        Assert.True(retry.IsSuccess, retry.Error.Message);

        Assert.Equal(SessionTurnClaimDisposition.Replayed, retry.Value.Disposition);

        Assert.Equal(SessionTurnClaimState.RestoredInterrupted, retry.Value.Claim.State);

        Assert.Equal(ErrorCodes.Hub.SessionTurnRestoredInterrupted, retry.Value.Claim.Outcome!.TerminalErrorCode);

        Assert.Null(retry.Value.ExecutorId);

        Assert.Equal(live.FutureAssistantEntryId, retry.Value.FutureAssistantEntryId);

        Assert.Equal(2, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));

        Assert.Equal(1, await ScalarAsync("SELECT COUNT(*) FROM session_turn_claims;"));

        Assert.Equal(1, await ScalarAsync("SELECT ConsumedFinalizationCount FROM installation_turn_quota_state;"));
    }

    [SkippableFact]
    public async Task Failure_recording_the_interrupted_claim_rolls_back_partial_content_and_finalization_together()
    {
        RequireSqlCipher();

        SessionTurnClaimLease live = await AcquireAsync();

        SessionTurnClaimStore claims = new(new FixedCovenantConnectionSource(Connection), new CovenantQuotaGuard(), live.OwnerBootId!.Value);

        using GrimoireTurnWriter writer = CreateClaimedWriter(claims);

        Result<GrimoireTurnWriter.TurnHandle> begun = await writer.BeginStreamedAssistantReplyAsync(
            new("hello", SessionId: live.Claim.SessionId), InvocationContexts.AttendedGlobalOnlySession(), "hello", "test-model",
            CancellationToken.None, live);

        Assert.True(begun.IsSuccess, begun.Error.Message);

        GrimoireTurnWriter.TurnHandle handle = begun.Value;

        await ExecuteAsync("CREATE TRIGGER fail_claim_interruption BEFORE UPDATE ON session_turn_claims WHEN NEW.StateCode=6 BEGIN SELECT RAISE(ABORT,'test interruption write failure'); END;");

        Assert.False(await writer.ResolveInterruptedAndMarkFinalizedAsync(handle, "paid partial answer", CancellationToken.None));

        Assert.Equal(string.Empty, await TextAsync("SELECT Content FROM Entries WHERE Role = 2;"));

        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM assistant_entry_finalizations;"));

        Assert.Equal(2, await ScalarAsync("SELECT StateCode FROM session_turn_claims;"));

        Assert.False(handle.IsFinalized);
    }

    private GrimoireTurnWriter CreateClaimedWriter(SessionTurnClaimStore claims) =>
        new(_repository, _repository, new SessionEventHub(NullLogger<SessionEventHub>.Instance), NullLogger<GrimoireTurnWriter>.Instance,
            turnCommitter: _repository, claimedBeginStore: _repository, claims: claims);

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_partial_reply_cannot_publish_from_a_forged_or_adopted_away_claim(bool adopted)
    {
        RequireSqlCipher();

        SessionTurnClaimLease live = await AcquireAsync();

        SessionTurnClaimStore claims = new(new FixedCovenantConnectionSource(Connection), new CovenantQuotaGuard(), live.OwnerBootId!.Value);

        using GrimoireTurnWriter writer = CreateClaimedWriter(claims);

        Result<GrimoireTurnWriter.TurnHandle> begun = await writer.BeginStreamedAssistantReplyAsync(
            new("hello", SessionId: live.Claim.SessionId), InvocationContexts.AttendedGlobalOnlySession(), "hello", "test-model",
            CancellationToken.None, live);

        Assert.True(begun.IsSuccess, begun.Error.Message);

        GrimoireTurnWriter.TurnHandle handle = begun.Value;

        if (adopted)
        {
            SessionTurnClaimStore restarted = new(new FixedCovenantConnectionSource(Connection), new CovenantQuotaGuard(), Guid.NewGuid());

            Result<SessionTurnClaimLease> takeover = await restarted.AcquireAsync(Identity(live.Claim), CancellationToken.None);

            Assert.True(takeover.IsSuccess, takeover.Error.Message);

            Assert.Equal(SessionTurnClaimDisposition.Adopted, takeover.Value.Disposition);
        }
        else
        {
            handle.ClaimLease = live with { Claim = live.Claim with { DependencyDigest = Digest(9) } };
        }

        Assert.False(await writer.ResolveInterruptedAndMarkFinalizedAsync(handle, "untrusted partial answer", CancellationToken.None));

        Assert.Equal(string.Empty, await TextAsync("SELECT Content FROM Entries WHERE Role = 2;"));

        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM assistant_entry_finalizations;"));

        Assert.Equal(2, await ScalarAsync("SELECT StateCode FROM session_turn_claims;"));
    }

    private static SessionTurnRequestIdentity Identity(SessionTurnClaim claim) =>
        new(claim.OriginInstallationId, claim.OriginRestoreEpoch, claim.ClientTurnId, claim.SessionId, claim.Surface,
            claim.RequestDigest, claim.DependencyDigest, claim.PreRequestHistoryWatermarkUtc,
            claim.PreRequestHistoryRevision, claim.InputSensitivityRevision);

    [SkippableTheory]
    [InlineData(false, "ArtifactId")]
    [InlineData(true, "ArtifactId")]
    [InlineData(true, "lower(ArtifactId)")]
    [InlineData(true, "lower(replace(ArtifactId,'-',''))")]
    public async Task A_committed_reply_payload_is_read_only_after_same_snapshot_clean_proof(bool protectedReply, string spelling)
    {
        RequireSqlCipher();

        SessionTurnClaimLease terminal = await CommitClaimAsync("protected original answer");

        if (protectedReply)
        {
            Result<LabeledArtifactWriteReceipt> labeled = await new ArtifactSensitivityLedger(new FixedCovenantConnectionSource(Connection)).LabelAsync(
            new DerivedArtifactWrite(SensitiveArtifactKind.AssistantEntry, terminal.FutureAssistantEntryId,
                terminal.Claim.SessionId, null, null, 0, DerivedArtifactContentDigest.ForText("protected original answer"),
                ContentSensitivity.CovenantDerived, GenerationProvenance.CreateExact([Guid.NewGuid()])), CancellationToken.None);

            Assert.True(labeled.IsSuccess, labeled.Error.Message);

            await ExecuteAsync("DROP TRIGGER artifact_sensitivity_guard_update; UPDATE artifact_sensitivity SET ArtifactId = " + spelling + ";");
        }

        int bodyReads = 0;

        Connection.CreateFunction("replay_content_probe", (string content) => { bodyReads++; return content; });

        await ExecuteAsync("""
            ALTER TABLE Entries RENAME TO replay_entries_data;
            CREATE VIEW Entries AS SELECT Id,SessionId,Role,replay_content_probe(Content) AS Content,
                ModelUsed,CreatedAt,Sequence,ToolCallId,ToolName,ToolArguments,IsPinned FROM replay_entries_data;
            """);

        Result<GrimoireEntryDto> replay = await _repository.ReadCleanCommittedReplyAsync(terminal, CancellationToken.None);

        if (protectedReply)
        {
            Assert.True(replay.IsFailure);

            Assert.Contains(replay.Error.Code, new[] { ErrorCodes.Covenant.OperatorAuthorityUnavailable, ErrorCodes.Covenant.Unavailable });

            Assert.Equal(0, bodyReads);
        }
        else
        {
            Assert.True(replay.IsSuccess, replay.Error.Message);

            Assert.Equal("protected original answer", replay.Value.Content);

            Assert.True(bodyReads > 0);
        }
    }

    [SkippableFact]
    public async Task A_forged_terminal_request_cannot_read_the_real_reply()
    {
        RequireSqlCipher();

        SessionTurnClaimLease terminal = await CommitClaimAsync("original answer");

        Result<GrimoireEntryDto> replay = await _repository.ReadCleanCommittedReplyAsync(
            terminal with { Claim = terminal.Claim with { RequestDigest = Digest(9) } }, CancellationToken.None);

        Assert.True(replay.IsFailure);
    }

    private async Task<SessionTurnClaimLease> CommitClaimAsync(string content)
    {
        SessionTurnClaimLease live = await AcquireAsync();

        AssistantReplyBeginReceipt begin = (await BeginAsync(live)).Value;

        Result<TurnCommitReceipt> committed = await _repository.CommitTurnAsync(new TurnCommitRequest(
            begin.AssistantEntryId, begin.SessionId, AssistantFinalizationOutcome.Committed,
            content, live.Claim.RequestDigest, ContentSensitivity.None, GenerationProvenance.CreateExact([])), CancellationToken.None);

        Assert.True(committed.IsSuccess, committed.Error.Message);

        SessionTurnClaimStore claims = new(new FixedCovenantConnectionSource(Connection), new CovenantQuotaGuard(), live.OwnerBootId!.Value);

        Result<SessionTurnClaim> completed = await claims.CompleteAsync(live, SessionTurnClaimOutcome.Committed(), CancellationToken.None);

        Assert.True(completed.IsSuccess, completed.Error.Message);

        return new SessionTurnClaimLease(completed.Value, SessionTurnClaimDisposition.Replayed,
            live.FutureAssistantEntryId, null, null, null);
    }

    private async Task AssertUnbegunAsync()
    {
        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM Entries;"));

        Assert.Equal(1, await ScalarAsync("SELECT StateCode FROM session_turn_claims;"));

        Assert.Equal(1, await ScalarAsync("SELECT StateCode FROM assistant_finalization_capacity_reservations;"));

        Assert.Equal(1, await ScalarAsync("SELECT ReservedFinalizationCount FROM installation_turn_quota_state;"));

        Assert.Equal(0, await ScalarAsync("SELECT ConsumedFinalizationCount FROM installation_turn_quota_state;"));
    }

    private async Task<Guid> CreateSessionAsync()
    {
        Result<Guid> created = await _repository.CreateBoundSessionAsync(CanonicalCampaignContext.GlobalOnly, "claimed turn", CancellationToken.None);

        Assert.True(created.IsSuccess, created.Error.Message);

        return created.Value;
    }

    private async Task<SessionTurnClaimLease> AcquireAsync()
    {
        Guid session = await CreateSessionAsync();

        await ExecuteAsync($"INSERT OR IGNORE INTO session_turn_quota_state(SessionId,ClaimCount,ReservedFinalizationCount,ConsumedFinalizationCount) VALUES('{session.ToString("D").ToUpperInvariant()}',0,0,0);");

        SessionTurnClaimStore claims = new(new FixedCovenantConnectionSource(Connection), new CovenantQuotaGuard(), Guid.NewGuid());

        Result<SessionTurnClaimLease> acquired = await claims.AcquireAsync(new SessionTurnRequestIdentity(
            Guid.NewGuid(), 0, Guid.NewGuid(), session, SessionTurnSurface.Intelligence, Digest(1), Digest(2), null, 0, 0), CancellationToken.None);

        Assert.True(acquired.IsSuccess, acquired.Error.Message);

        return acquired.Value;
    }

    private ValueTask<Result<AssistantReplyBeginReceipt>> BeginAsync(SessionTurnClaimLease lease) =>
        _repository.BeginClaimedAssistantReplyAsync(lease, CanonicalCampaignContext.GlobalOnly, "hello", "test-model", CancellationToken.None);

    private async Task SetSensitivityAsync(Guid session, long revision)
    {
        await using SqliteCommand command = Connection.CreateCommand();

        command.CommandText = "INSERT INTO session_sensitivity_state(SessionId,TaintedArtifactCount,MaximumSensitivityCode,GenerationProvenanceDigest,Revision,UpdatedAtUtc) VALUES($session,0,0,$digest,$revision,'2026-10-01T00:00:00.0000000+00:00');";

        _ = command.Parameters.AddWithValue("$session", session.ToString("D").ToUpperInvariant());

        _ = command.Parameters.AddWithValue("$digest", new byte[32]);

        _ = command.Parameters.AddWithValue("$revision", revision);

        _ = await command.ExecuteNonQueryAsync();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using SqliteCommand command = Connection.CreateCommand();

        command.CommandText = sql;

        _ = await command.ExecuteNonQueryAsync();
    }

    private async Task<long> ScalarAsync(string sql)
    {
        await using SqliteCommand command = Connection.CreateCommand();

        command.CommandText = sql;

        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private async Task<string?> TextAsync(string sql)
    {
        await using SqliteCommand command = Connection.CreateCommand();

        command.CommandText = sql;

        return await command.ExecuteScalarAsync() as string;
    }

    private static CovenantDigest Digest(byte seed) => new(Enumerable.Repeat(seed, 32).ToArray());

    private static void RequireSqlCipher() => Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);
}
