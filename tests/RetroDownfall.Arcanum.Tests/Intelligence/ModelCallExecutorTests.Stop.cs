using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class ModelCallExecutorTests
{
    [Fact]
    public async Task A_late_continuation_cannot_dispatch_after_the_stopped_work_has_settled()
    {
        WorkStopWithDelayedCallbacks work = new();

        using IDisposable active = work.Attempt.Enter();

        try
        {
            await work.StopAsync();
        }
        finally
        {
            await work.DisposeAsync();
        }

        using ScriptingChatClient chat = new("unexpected dispatch");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ModelCallExecutor().ExecuteBufferedAsync(
            chat, [new ChatMessage(ChatRole.User, "late continuation")], new ChatOptions(),
            UnrestrictedTurnBudget.Instance, ModelCallPurpose.ToolContinuation, CancellationToken.None));

        Assert.Equal(0, chat.CallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accepted_stop_prevents_provider_dispatch_while_attempt_cancellation_is_delayed(bool streaming)
    {
        await using WorkStopWithDelayedCallbacks work = new();

        using IDisposable active = work.Attempt.Enter();

        using ScriptingChatClient chat = new("unexpected dispatch");

        ModelCallExecutor executor = new();

        IList<ChatMessage> messages = [new(ChatRole.User, "continue the tool loop")];

        ChatOptions options = new();

        if (streaming)
        {
            await using IAsyncEnumerator<ModelCallUpdate> updates = executor.ExecuteStreamingAsync(
                chat, messages, options, UnrestrictedTurnBudget.Instance, ModelCallPurpose.ToolContinuation,
                work.Attempt.Token).GetAsyncEnumerator();

            Assert.True(await updates.MoveNextAsync());

            Assert.IsType<ModelCallProgressUpdate>(updates.Current);

            Assert.Equal(0, chat.CallCount);

            await work.StopAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                _ = await updates.MoveNextAsync();
            });
        }
        else
        {
            await work.StopAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteBufferedAsync(
                chat, messages, options, UnrestrictedTurnBudget.Instance, ModelCallPurpose.ToolCompatibilityRetry,
                work.Attempt.Token));
        }

        Assert.Equal(0, chat.CallCount);
    }
}
