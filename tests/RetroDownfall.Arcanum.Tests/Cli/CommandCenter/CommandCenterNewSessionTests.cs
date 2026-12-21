using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Cli.CommandCenter;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Coordination;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed class CommandCenterNewSessionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_new_session_resets_the_binding_and_optionally_keeps_the_transcript(bool clearTranscript)
    {
        CommandCenterState state = new(new SessionLogBuffer()) { SessionId = Guid.NewGuid() };

        SessionLogEntry previous = state.Log.Append(SessionLogEntryKind.User, "the previous conversation");

        CreateWorkspace().StartNewSession(state, clearTranscript);

        Assert.Null(state.SessionId);

        if (clearTranscript)
        {
            Assert.Empty(state.Log.Snapshot());
        }
        else
        {
            Assert.Same(previous, Assert.Single(state.Log.Snapshot()));
        }
    }

    private static SessionWorkspaceService CreateWorkspace() =>
        new(
            new ArcanumApiClient(
                new FakeHttpClientFactory(),
                ArcanumApiCredentialLeaseTestFactory.Create("test-key")),
            new NoLastSessionStore(),
            NullLogger<SessionWorkspaceService>.Instance);

    /// <summary>Starting a session reaches neither the host nor the stored last session.</summary>
    private sealed class NoLastSessionStore : ILastSessionStore
    {
        public Guid? GetLastSessionId() => null;

        public Task<ArcanumClientMutationResult<CliContextDocument>> SaveSessionIdAsync(
            Guid id,
            Func<Guid, CancellationToken, Task<Result<bool>>> revalidateAsync,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Starting a new session must not save a last session.");
    }
}
