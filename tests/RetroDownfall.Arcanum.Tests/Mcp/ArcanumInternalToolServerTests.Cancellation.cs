using System.Globalization;
using System.Text.Json;
using RetroDownfall.Arcanum.Infrastructure.Mcp.Protocol;

namespace RetroDownfall.Arcanum.Tests.Mcp;

public sealed partial class ArcanumInternalToolServerTests
{
    private static readonly TimeSpan RegistrationTestDeadline = TimeSpan.FromSeconds(25);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_follows_wire_order_across_a_stalled_registration_or_dispatch(bool beforeRegistration)
    {
        using ManualResetEventSlim register = new();

        using ManualResetEventSlim dispatch = new();

        await using TestMcpSession session = await CreateSessionAsync();

        TaskCompletionSource registrationStalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource workerStalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        if (beforeRegistration)
        {
            session.Server.BeforeToolCallRegistrationForTesting = () =>
            {
                registrationStalled.TrySetResult();

                Assert.True(register.Wait(RegistrationTestDeadline));
            };
        }

        HoldToolDispatch(session, workerStalled, dispatch);

        const int id = 9240;

        try
        {
            await session.WriteRequestWithFixedIdAsync(id, "tools/call", CancellationProbeParameters());

            await (beforeRegistration ? registrationStalled.Task : workerStalled.Task).WaitAsync(RegistrationTestDeadline);

            Assert.Equal(beforeRegistration ? 0 : 1, session.ActiveToolCallCount);

            await session.SendCancelNotificationAsync(id);

            if (beforeRegistration)
            {
                // The latch establishes ordering. Elapsed time only crosses the former tombstone TTL.
                await Task.Delay(TimeSpan.FromSeconds(6));

                register.Set();

                await workerStalled.Task.WaitAsync(RegistrationTestDeadline);
            }

            await PassCancellationReaderAsync(session);

            Assert.True(session.GetToolCancellation(id.ToString(CultureInfo.InvariantCulture)).IsCancellationRequested);
        }
        finally
        {
            register.Set();

            dispatch.Set();
        }

        await AssertCancelledWithoutWritingAsync(session);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_distinguishes_numeric_ids_from_their_string_spelling(bool registeredAsString)
    {
        using ManualResetEventSlim dispatch = new();

        await using TestMcpSession session = await CreateSessionAsync();

        TaskCompletionSource workerStalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        HoldToolDispatch(session, workerStalled, dispatch);

        const int id = 9241;

        string spelling = id.ToString(CultureInfo.InvariantCulture);

        JsonElement number = JsonSerializer.SerializeToElement(id, McpJsonSerializerContext.Default.Int32);

        JsonElement text = JsonSerializer.SerializeToElement(spelling, McpJsonSerializerContext.Default.String);

        JsonElement exact = registeredAsString ? text : number;

        JsonElement wrong = registeredAsString ? number : text;

        try
        {
            await session.WriteRequestWithFixedIdAsync(exact, "tools/call", CancellationProbeParameters());

            await workerStalled.Task.WaitAsync(RegistrationTestDeadline);

            CancellationToken tool = session.GetToolCancellation(spelling);

            await session.SendCancelNotificationAsync(wrong);

            await PassCancellationReaderAsync(session);

            Assert.False(tool.IsCancellationRequested);

            await session.SendCancelNotificationAsync(exact);

            await PassCancellationReaderAsync(session);

            Assert.True(tool.IsCancellationRequested);
        }
        finally
        {
            dispatch.Set();
        }

        await AssertCancelledWithoutWritingAsync(session);
    }

    [Fact]
    public async Task Unknown_cancellations_leave_no_retained_state_for_later_request_ids()
    {
        await using TestMcpSession session = await CreateSessionAsync();

        const int first = 30_000;

        const int last = first + 1_023;

        for (int id = first; id <= last; id++)
        {
            await session.SendCancelNotificationAsync(id);
        }

        await PassCancellationReaderAsync(session);

        Assert.Equal(0, session.ActiveToolCallCount);

        using JsonDocument parameters = JsonDocument.Parse("""{"name":"list_directory","arguments":{"relativePath":"."}}""");

        foreach (int id in new[] { first, last })
        {
            await session.WriteRequestWithFixedIdAsync(id, "tools/call", parameters.RootElement);

            JsonRpcResponse response = await session.ReadNextResponseAsync().WaitAsync(RegistrationTestDeadline);

            Assert.Equal(id, response.Id.GetInt32());

            Assert.Null(response.Error);

            McpToolsCallResultWire? result = JsonSerializer.Deserialize(
                response.Result!.Value, McpJsonSerializerContext.Default.McpToolsCallResultWire);

            Assert.NotNull(result);

            Assert.False(result.IsError);
        }

        Assert.Equal(0, session.ActiveToolCallCount);
    }

    private static void HoldToolDispatch(
        TestMcpSession session, TaskCompletionSource workerStalled, ManualResetEventSlim dispatch)
    {
        session.Server.LineHandlerFaultForTesting = line =>
        {
            if (line.Contains("\"tools/call\"", StringComparison.Ordinal))
            {
                workerStalled.TrySetResult();

                Assert.True(dispatch.Wait(RegistrationTestDeadline));
            }

            return null;
        };
    }

    private static async Task PassCancellationReaderAsync(TestMcpSession session)
    {
        JsonRpcResponse? barrier = await session.SendRequestWithTimeoutAsync("tools/list", null, RegistrationTestDeadline);

        Assert.NotNull(barrier);

        Assert.Null(barrier.Error);

        Assert.True(barrier.Result!.Value.TryGetProperty("tools", out _));
    }

    private static JsonElement CancellationProbeParameters()
    {
        using JsonDocument document = JsonDocument.Parse(
            """{"name":"write_file","arguments":{"relativePath":"cancelled-queued.txt","content":"unexpected write"}}""");

        return document.RootElement.Clone();
    }

    private async Task AssertCancelledWithoutWritingAsync(TestMcpSession session)
    {
        JsonRpcResponse response = await session.ReadNextResponseAsync().WaitAsync(RegistrationTestDeadline);

        Assert.Null(response.Error);

        McpToolsCallResultWire? result = JsonSerializer.Deserialize(
            response.Result!.Value, McpJsonSerializerContext.Default.McpToolsCallResultWire);

        Assert.NotNull(result);

        Assert.True(result.IsError);

        Assert.Equal("Tool call was cancelled.", Assert.Single(result.Content).Text);

        Assert.False(File.Exists(Path.Combine(_workspace.Root, "cancelled-queued.txt")));

        Assert.Equal(0, session.ActiveToolCallCount);
    }
}
