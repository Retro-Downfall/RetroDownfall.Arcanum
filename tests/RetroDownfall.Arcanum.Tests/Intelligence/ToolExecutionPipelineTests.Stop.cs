using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class ToolExecutionPipelineTests
{
    [Fact]
    public async Task Accepted_stop_closes_tool_effect_admission_while_attempt_cancellation_is_delayed()
    {
        await using WorkStopWithDelayedCallbacks work = new();

        await work.StopAsync();

        Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            using InferenceWorkAttempt.ToolEffect effect = work.Attempt.BeginToolEffect();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accepted_stop_during_tool_audit_prevents_invocation(bool tolerateFailures)
    {
        await using WorkStopWithDelayedCallbacks work = new();

        using IDisposable active = work.Attempt.Enter();

        int calls = 0;

        ChatOptions tools = new()
        {
            Tools = [AIFunctionFactory.Create(() => ++calls, "test_tool")],
        };

        bool stopSent = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreatePipeline().ProcessSingleToolCallAsync(
            new FunctionCallContent("call", "test_tool"), new PingRequest("run tool"), tools,
            activeSpell: null, sessionId: null, turnContext: new ToolExecutionPipeline.TurnContext(),
            suppressInvocationFailures: tolerateFailures, cancellationToken: work.Attempt.Token,
            liveWardEmit: async (_, _) =>
            {
                if (stopSent) return;

                stopSent = true;

                await work.StopAsync();
            }));

        Assert.True(stopSent);

        Assert.Equal(0, calls);
    }
}
