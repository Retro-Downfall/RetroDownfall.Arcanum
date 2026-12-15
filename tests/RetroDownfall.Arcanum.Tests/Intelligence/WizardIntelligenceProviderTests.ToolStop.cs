using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Api.Tower;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class WizardIntelligenceProviderTests
{
    [Theory]
    [InlineData(false, "interrupted")]
    [InlineData(true, "stopped")]
    public async Task Stop_settlement_reports_whether_an_owned_tool_finished_cleanup(bool finishWithinGrace, string expectedState)
    {
        TaskCompletionSource toolEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource releaseTool = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource toolFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);

        const string toolName = "blocked_tool";

        async Task<string> RunToolAsync()
        {
            toolEntered.TrySetResult();

            await releaseTool.Task.ConfigureAwait(false);

            toolFinished.TrySetResult();

            return "released";
        }

        FakeMcpConnectionManager mcp = new();

        mcp.Tools.Add(AIFunctionFactory.Create(RunToolAsync, toolName, "Waits for tool cleanup."));

        ScriptingChatClient chat = new();

        chat.EnqueueStreamToolCall(toolName);

        WizardIntelligenceProvider wizard = CreateWizard(chat, mcp: mcp);

        PingRequest request = BaseRequest() with { Prompt = "Call the tool", SkipSpellRouting = true };

        InferenceWorkRegistry registry = new(TimeProvider.System, NullLogger<InferenceWorkRegistry>.Instance);

        InferenceWorkRegistry.Work work = registry.Begin(request);

        work.MarkRunning(request);

        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();

        DefaultHttpContext context = new() { RequestServices = services };

        context.Features.Set(work);

        using MemoryStream body = new();

        context.Response.Body = body;

        TimeSpan guard = TimeSpan.FromSeconds(15);

        Task writing = InferenceExecuteWriter.WriteStreamAsync(
            context, wizard, request, CancellationToken.None, heartbeatInterval: TimeSpan.Zero);

        try
        {
            await toolEntered.Task.WaitAsync(guard);

            Assert.Equal("stopRequested", registry.Stop(work.Id)?.State);

            if (finishWithinGrace) releaseTool.TrySetResult();

            await writing.WaitAsync(guard);

            await work.SettleAsync().WaitAsync(guard);

            Assert.Equal(finishWithinGrace, toolFinished.Task.IsCompleted);

            Assert.Equal(expectedState, registry.Get(work.Id)?.State);

            Assert.Contains(ErrorCodes.Hub.InferenceStopped, Encoding.UTF8.GetString(body.ToArray()), StringComparison.Ordinal);

            Assert.Equal(1, chat.StreamingCallCount);
        }
        finally
        {
            releaseTool.TrySetResult();

            await writing.WaitAsync(guard);

            if (toolEntered.Task.IsCompleted) await toolFinished.Task.WaitAsync(guard);

            if (!work.IsSettled) await work.SettleAsync().WaitAsync(guard);
        }
    }
}
