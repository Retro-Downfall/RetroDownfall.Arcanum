using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Cli.CommandCenter;
using RetroDownfall.Arcanum.Cli.Infrastructure;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Coordination;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed class CommandCenterSessionConcurrencyTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(15);
    private static readonly DateTimeOffset Epoch = new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Active_turn_rejects_another_submit_but_cancel_remains_available(bool holdDiscovery)
    {
        TaskCompletionSource entered = NewSignal();
        TaskCompletionSource discovering = NewSignal();
        using Handler handler = new(async (request, token) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/intelligence/work")
            {
                discovering.TrySetResult();

                if (holdDiscovery) await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (path == "/api/intelligence/ping-stream")
            {
                entered.TrySetResult();
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            }

            return DefaultResponse(request);
        });
        await using Harness h = new(handler);
        Task first = h.Submit("first");
        await entered.Task.WaitAsync(HangGuard);
        try
        {
            Assert.False(h.State.TryBeginTurn());

            await h.SendAsync("second").WaitAsync(HangGuard);
            Assert.Contains("No active host turn", h.State.FooterHint, StringComparison.Ordinal);
            Assert.Single(handler.Paths, static p => p.Contains("intelligence", StringComparison.Ordinal));
            Assert.True(h.State.Generating);
            Task stop = h.StopAsync();

            await discovering.Task.WaitAsync(HangGuard);

            if (holdDiscovery)
            {
                Assert.False(stop.IsCompleted);
                Assert.Contains("Requesting Stop", h.State.StopStatus, StringComparison.Ordinal);
                await h.StopAsync().WaitAsync(HangGuard);
            }

            await stop.WaitAsync(HangGuard);
            await first.WaitAsync(HangGuard);
            Assert.False(h.State.Generating);
            Assert.Null(h.State.TurnCts);
        }
        finally
        {
            h.Cancellation.Cancel();
            await first.WaitAsync(HangGuard);
        }
    }

    [Fact]
    public async Task Busy_send_keeps_the_draft_after_a_lost_reply_and_retries_exactly_the_same_attachment_snapshot()
    {
        const string draft = "Use this correction in the current turn.";

        Guid workId = Guid.NewGuid();

        Guid reference = Guid.NewGuid();

        TempWorkspace workspace = new();

        await workspace.InitializeAsync();

        string path = workspace.WriteFile("notes.txt", "snapshot at send time");

        ConcurrentQueue<string> sent = new();

        using HeldStream originalTurn = new();

        using Handler handler = new(async (request, token) =>
        {
            string route = request.RequestUri!.AbsolutePath;
            if (route == "/api/intelligence/ping-stream")
            {
                HttpResponseMessage stream = new(HttpStatusCode.OK)
                {
                    Content = new StreamContent(originalTurn),
                };
                stream.Headers.Add("X-Arcanum-Work-Id", workId.ToString("D"));
                return stream;
            }

            if (route.EndsWith("/messages", StringComparison.Ordinal))
            {
                Assert.Equal(HttpMethod.Post, request.Method);

                Assert.Equal($"/api/intelligence/work/{workId:D}/messages", route);

                string wire = await request.Content!.ReadAsStringAsync(token);

                sent.Enqueue(wire);

                if (sent.Count == 1)
                {
                    throw new HttpRequestException("Lost the receipt after the server read the body.");
                }

                using JsonDocument input = JsonDocument.Parse(wire);

                Guid messageId = input.RootElement.GetProperty("messageId").GetGuid();

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"data":{"workId":"{{workId:D}}","messageId":"{{messageId:D}}","order":1,"state":"pending"},"isSuccess":true,"error":null}""",
                        Encoding.UTF8, "application/json"),
                };
            }

            return DefaultResponse(request);
        });

        await using Harness h = new(handler);

        h.State.WorkingDirectory = workspace.Root;

        Task first = h.Submit("original work");

        try
        {
            await originalTurn.Reading.Task.WaitAsync(HangGuard);

            h.State.StageAttachmentPath(path);

            h.State.StageAttachmentReference(reference);

            await h.SendAsync(draft).WaitAsync(HangGuard);

            string originalWire = Assert.Single(sent);

            using (JsonDocument json = JsonDocument.Parse(originalWire))
            {
                Assert.NotEqual(Guid.Empty, json.RootElement.GetProperty("messageId").GetGuid());

                JsonElement input = json.RootElement.GetProperty("input");

                Assert.StartsWith(draft, input.GetProperty("prompt").GetString(), StringComparison.Ordinal);

                Assert.Equal(reference, input.GetProperty("attachmentReferences")[0].GetGuid());

                Assert.Equal("snapshot at send time", input.GetProperty("attachedFiles")[0].GetProperty("content").GetString());
            }

            Assert.Equal(draft, h.State.WorkMessageDraft?.ComposerText);

            Assert.Null(h.Acknowledged);

            Assert.Equal(path, Assert.Single(h.State.StagedAttachmentPaths));

            Assert.Equal(reference, Assert.Single(h.State.StagedAttachmentReferences));

            Assert.Contains("unconfirmed", h.State.FooterHint, StringComparison.OrdinalIgnoreCase);

            workspace.WriteFile("notes.txt", "a later change must not be sent under the same message ID");

            await h.SendAsync(draft).WaitAsync(HangGuard);

            Assert.Equal(new[] { originalWire, originalWire }, sent.ToArray());

            CommandCenterWorkMessageDraft acknowledged = Assert.IsType<CommandCenterWorkMessageDraft>(h.Acknowledged);

            Assert.True(acknowledged.Acknowledged);

            Assert.True(h.State.TryClearStagedIfUnchanged(acknowledged.Staged));

            Assert.Empty(h.State.StagedAttachmentPaths);

            Assert.Empty(h.State.StagedAttachmentReferences);

            Assert.Single(handler.Paths, route => route == "/api/intelligence/ping-stream");

            Assert.True(h.State.Generating);

            Assert.DoesNotContain(h.State.Log.Snapshot(), entry => entry.Kind == SessionLogEntryKind.User && entry.Text == draft);
        }
        finally
        {
            originalTurn.Release.TrySetResult();

            await first.WaitAsync(HangGuard);

            await workspace.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Busy_send_keeps_attachments_staged_while_waiting_for_the_host_reply(bool accepted)
    {
        Guid workId = Guid.NewGuid();

        Guid firstAttachment = Guid.NewGuid();

        Guid laterAttachment = Guid.NewGuid();

        TaskCompletionSource messageRead = NewSignal();

        TaskCompletionSource release = NewSignal();

        using HeldStream originalTurn = new();

        using Handler handler = new(async (request, token) =>
        {
            string route = request.RequestUri!.AbsolutePath;
            if (route == "/api/intelligence/ping-stream")
            {
                HttpResponseMessage stream = new(HttpStatusCode.OK)
                {
                    Content = new StreamContent(originalTurn),
                };
                stream.Headers.Add("X-Arcanum-Work-Id", workId.ToString("D"));
                return stream;
            }

            if (route == $"/api/intelligence/work/{workId:D}/messages")
            {
                using JsonDocument submitted = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));

                Guid messageId = submitted.RootElement.GetProperty("messageId").GetGuid();

                messageRead.TrySetResult();

                await release.Task.WaitAsync(token);

                string body = accepted
                    ? $$"""{"data":{"workId":"{{workId:D}}","messageId":"{{messageId:D}}","order":1,"state":"pending"},"isSuccess":true,"error":null}"""
                    : """{"data":null,"isSuccess":false,"error":{"code":"Hub.InferenceWorkNotFound","message":"That work has settled."}}""";

                return new HttpResponseMessage(accepted ? HttpStatusCode.OK : HttpStatusCode.Conflict)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
            }

            return DefaultResponse(request);
        });

        await using Harness h = new(handler);

        Task turn = h.Submit("original turn");

        Task? pickUp = null;

        try
        {
            await originalTurn.Reading.Task.WaitAsync(HangGuard);

            h.State.StageAttachmentReference(firstAttachment);

            pickUp = h.SendAsync("first correction");

            await Task.WhenAny(pickUp, messageRead.Task).WaitAsync(HangGuard);

            Assert.True(messageRead.Task.IsCompleted, "The busy send did not reach the host.");

            h.State.StageAttachmentReference(laterAttachment);

            release.TrySetResult();

            await pickUp.WaitAsync(HangGuard);

            if (accepted)
            {
                CommandCenterWorkMessageDraft acknowledged = Assert.IsType<CommandCenterWorkMessageDraft>(h.Acknowledged);

                Assert.Equal("first correction", acknowledged.ComposerText);

                Assert.Equal(firstAttachment, Assert.Single(acknowledged.Staged.References));

                Assert.False(h.State.TryClearStagedIfUnchanged(acknowledged.Staged));
            }
            else
            {
                Assert.Null(h.Acknowledged);
            }

            Assert.Contains(firstAttachment, h.State.StagedAttachmentReferences);

            Assert.Contains(laterAttachment, h.State.StagedAttachmentReferences);

            Assert.Equal(accepted ? "Message queued for the active turn." : "That work has settled.", h.State.FooterHint);
        }
        finally
        {
            release.TrySetResult();

            originalTurn.Release.TrySetResult();

            await turn.WaitAsync(HangGuard);

            if (pickUp is not null)
            {
                await pickUp.WaitAsync(HangGuard);
            }
        }
    }

    [Fact]
    public async Task A_steered_attempt_keeps_prior_partial_text_and_renders_each_consumed_correction_once()
    {
        Guid workId = Guid.NewGuid();

        Guid attemptId = Guid.NewGuid();

        Guid first = Guid.NewGuid();

        Guid second = Guid.NewGuid();

        using Handler handler = new((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/intelligence/ping-stream")
            {
                return Task.FromResult(DefaultResponse(request));
            }

            string[] frames =
            [
                """{"type":"token","message":"","data":"Partial first answer."}""",
                Continuation(first, 1, "Use the local database."),
                Continuation(first, 1, "Use the local database."),
                Continuation(second, 2, "Run the focused tests."),
                """{"type":"token","message":"","data":"New response."}""",
                """{"type":"result","message":"done"}""",
            ];
            HttpResponseMessage stream = new(HttpStatusCode.OK)
            {
                Content = new StringContent(string.Join('\n', frames) + "\n", Encoding.UTF8, "application/x-ndjson"),
            };

            stream.Headers.Add("X-Arcanum-Work-Id", workId.ToString("D"));

            return Task.FromResult(stream);
        });

        await using Harness h = new(handler);

        await h.Submit("Original goal.").WaitAsync(HangGuard);

        SessionLogEntry[] turns = h.State.Log.Snapshot()
            .Where(entry => entry.Kind is SessionLogEntryKind.User or SessionLogEntryKind.Assistant)
            .ToArray();

        Assert.Collection(turns,
            entry => Assert.Equal("Original goal.", entry.Text),
            entry =>
            {
                Assert.StartsWith("Partial first answer.", entry.Text, StringComparison.Ordinal);
                Assert.Contains("steering", entry.Text, StringComparison.OrdinalIgnoreCase);
                Assert.False(entry.Streaming);
            },
            entry => Assert.Equal("Use the local database.", entry.Text),
            entry => Assert.Equal("Run the focused tests.", entry.Text),
            entry => Assert.Equal("New response.", entry.Text));

        string Continuation(Guid messageId, int order, string text) =>
            $$"""{"type":"workContinuation","message":"Continuing this work.","data":"{{text}}","workMessage":{"workId":"{{workId:D}}","messageId":"{{messageId:D}}","order":{{order}},"state":"consumed","attemptId":"{{attemptId:D}}"} }""";
    }

    [Fact]
    public async Task Stop_sends_the_first_streams_exact_work_id_and_its_late_failure_leaves_the_next_turn_alone()
    {
        Guid firstWork = Guid.NewGuid();
        Guid secondWork = Guid.NewGuid();
        TaskCompletionSource stopEntered = NewSignal();
        TaskCompletionSource releaseStopReply = NewSignal();
        using HeldStream firstStream = new();
        using HeldStream secondStream = new();
        int streams = 0;

        using Handler handler = new(async (request, token) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/intelligence/ping-stream")
            {
                bool first = Interlocked.Increment(ref streams) == 1;
                HttpResponseMessage stream = new(HttpStatusCode.OK)
                {
                    Content = new StreamContent(first ? firstStream : secondStream),
                };
                stream.Headers.Add("X-Arcanum-Work-Id", (first ? firstWork : secondWork).ToString("D"));
                return stream;
            }

            if (path.EndsWith("/stop", StringComparison.Ordinal))
            {
                Assert.Equal($"/api/intelligence/work/{firstWork:D}/stop", path);

                stopEntered.TrySetResult();

                await releaseStopReply.Task.WaitAsync(token);

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return DefaultResponse(request);
        });

        await using Harness h = new(handler);
        Task firstTurn = h.Submit("first turn");
        Task? stop = null;
        Task? secondTurn = null;

        try
        {
            await firstStream.Reading.Task.WaitAsync(HangGuard);

            stop = h.StopAsync();

            await Task.WhenAny(stop, stopEntered.Task).WaitAsync(HangGuard);

            Assert.True(stopEntered.Task.IsCompleted, "The Cancel action sent no exact host Stop request.");

            Assert.False(stop.IsCompleted);

            CancellationTokenSource firstOwner = Assert.IsAssignableFrom<CancellationTokenSource>(h.State.TurnCts);

            Assert.False(firstOwner.IsCancellationRequested);

            await h.StopAsync().WaitAsync(HangGuard);

            Assert.True(firstOwner.IsCancellationRequested, "A second Cancel must release the local stream while host Stop is pending.");

            Assert.Single(handler.Paths, path => path.EndsWith("/stop", StringComparison.Ordinal));

            // The old stream settles before the separate Stop reply returns.
            await firstTurn.WaitAsync(HangGuard);

            secondTurn = h.Submit("next turn");

            await secondStream.Reading.Task.WaitAsync(HangGuard);

            CancellationTokenSource nextOwner = Assert.IsAssignableFrom<CancellationTokenSource>(h.State.TurnCts);

            releaseStopReply.TrySetResult();

            await stop.WaitAsync(HangGuard);

            Assert.False(nextOwner.IsCancellationRequested);

            Assert.False(secondTurn.IsCompleted);
        }
        finally
        {
            releaseStopReply.TrySetResult();

            firstStream.Release.TrySetResult();

            secondStream.Release.TrySetResult();

            await firstTurn.WaitAsync(HangGuard);

            if (stop is not null)
            {
                await stop.WaitAsync(HangGuard);
            }

            if (secondTurn is not null)
            {
                await secondTurn.WaitAsync(HangGuard);
            }
        }
    }

    [Fact]
    public async Task Stop_discovers_the_exact_submission_before_stream_headers_arrive()
    {
        Guid workId = Guid.NewGuid();
        Guid unrelated = Guid.NewGuid();
        Guid? submission = null;
        TaskCompletionSource requestEntered = NewSignal();
        TaskCompletionSource stopAccepted = NewSignal();
        int discoveries = 0;

        using Handler handler = new(async (request, token) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/intelligence/ping-stream")
            {
                if (request.Headers.TryGetValues("X-Arcanum-Submission-Id", out IEnumerable<string>? values)
                    && Guid.TryParse(Assert.Single(values), out Guid received))
                {
                    submission = received;
                }

                requestEntered.TrySetResult();
                await stopAccepted.Task.WaitAsync(token);

                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent(
                        """{"isSuccess":false,"error":{"code":"Hub.InferenceStopped","message":"The inference was stopped by the operator."}}""",
                        Encoding.UTF8, "application/json"),
                };
            }

            if (path == "/api/intelligence/work" && request.Method == HttpMethod.Get)
            {
                InferenceWorkStatusDto distractor = new(unrelated, null, Epoch, "preparing", Guid.NewGuid());
                InferenceWorkStatusDto[] visible = Interlocked.Increment(ref discoveries) == 1
                    ? [distractor] : [distractor, new(workId, null, Epoch, "preparing", submission)];

                return Json(new ApiResponse<InferenceWorkStatusDto[]>(visible, true, null),
                    ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDtoArray);
            }

            if (path == $"/api/intelligence/work/{workId:D}/stop" && request.Method == HttpMethod.Post)
            {
                stopAccepted.TrySetResult();
                return WorkStatus(workId, "stopRequested");
            }

            if (path == $"/api/intelligence/work/{workId:D}" && request.Method == HttpMethod.Get)
                return WorkStatus(workId, "stopped");

            return DefaultResponse(request);
        });

        await using Harness h = new(handler);
        Task turn = h.Submit("stop while preparation holds the response");
        try
        {
            await requestEntered.Task.WaitAsync(HangGuard);

            Assert.True(submission.HasValue && submission.Value != Guid.Empty, "The stream request must be discoverable before its headers return.");

            await h.StopAsync().WaitAsync(HangGuard);
            await turn.WaitAsync(HangGuard);

            Assert.Equal(2, discoveries);
            Assert.Single(handler.Paths, path => path == $"/api/intelligence/work/{workId:D}/stop");
            Assert.DoesNotContain(handler.Paths, path => path.StartsWith($"/api/intelligence/work/{unrelated:D}", StringComparison.Ordinal));
            Assert.Contains(h.State.Log.Snapshot(), entry => entry.Kind == SessionLogEntryKind.Status
                && entry.Text.Contains("stopped by the operator", StringComparison.Ordinal));
        }
        finally
        {
            stopAccepted.TrySetResult();
            await turn.WaitAsync(HangGuard);
        }
    }

    [Fact]
    public async Task Stop_keeps_status_visible_until_the_host_reports_settlement_after_stream_eof()
    {
        Guid workId = Guid.NewGuid();
        TaskCompletionSource readingSettlement = NewSignal();
        TaskCompletionSource settle = NewSignal();
        using HeldStream stream = new();

        using Handler handler = new(async (request, token) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/intelligence/ping-stream")
            {
                HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(stream) };
                response.Headers.Add("X-Arcanum-Work-Id", workId.ToString("D"));

                return response;
            }

            if (path == $"/api/intelligence/work/{workId:D}/stop")
                return WorkStatus(workId, "stopRequested");

            if (path == $"/api/intelligence/work/{workId:D}")
            {
                readingSettlement.TrySetResult();
                await settle.Task.WaitAsync(token);
                return WorkStatus(workId, "interrupted");
            }

            return DefaultResponse(request);
        });

        await using Harness h = new(handler);
        Task turn = h.Submit("stop and observe settlement");
        Task? stop = null;
        try
        {
            await stream.Reading.Task.WaitAsync(HangGuard);

            stop = h.StopAsync();
            await Task.WhenAny(stop, readingSettlement.Task).WaitAsync(HangGuard);

            Assert.True(readingSettlement.Task.IsCompleted, "The Stop acknowledgement must be followed by an exact status read.");
            Assert.Contains("Stop requested", h.State.StopStatus, StringComparison.Ordinal);

            stream.Release.TrySetResult();
            await stream.EndOfStream.Task.WaitAsync(HangGuard);

            Assert.True(h.State.Generating);
            Assert.Contains("Stop requested", h.State.StopStatus, StringComparison.Ordinal);

            settle.TrySetResult();
            await Task.WhenAll(stop, turn).WaitAsync(HangGuard);

            Assert.False(h.State.Generating);
            Assert.Null(h.State.StopStatus);
            Assert.Contains("interrupted", h.State.FooterHint, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            stream.Release.TrySetResult();
            settle.TrySetResult();
            await Task.WhenAll(turn, stop ?? Task.CompletedTask).WaitAsync(HangGuard);
        }
    }

    [Theory]
    [InlineData("completed", "Work already completed")]
    [InlineData("stopRequested", "Stop settlement could not be confirmed")]
    public async Task Stop_reports_the_confirmed_outcome_or_lost_status_read_while_the_stream_is_open(
        string acknowledgement, string expectedStatus)
    {
        Guid workId = Guid.NewGuid();
        using HeldStream stream = new("""{"type":"result","message":"Complete","data":"5"}""");

        using Handler handler = new((request, _) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/intelligence/ping-stream")
            {
                HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(stream) };
                response.Headers.Add("X-Arcanum-Work-Id", workId.ToString("D"));

                return Task.FromResult(response);
            }

            if (path == $"/api/intelligence/work/{workId:D}/stop")
                return Task.FromResult(WorkStatus(workId, acknowledgement));

            if (path == $"/api/intelligence/work/{workId:D}")
                throw new InvalidOperationException("Status transport could not read the response.");

            return Task.FromResult(DefaultResponse(request));
        });

        await using Harness h = new(handler);
        Task turn = h.Submit("observe Stop while the original stream is still open");
        try
        {
            await stream.Reading.Task.WaitAsync(HangGuard);
            CancellationTokenSource owner = Assert.IsAssignableFrom<CancellationTokenSource>(h.State.TurnCts);

            await h.StopAsync().WaitAsync(HangGuard);

            Assert.False(owner.IsCancellationRequested);
            Assert.Contains(expectedStatus, h.State.StopStatus, StringComparison.Ordinal);
            Assert.Equal(acknowledgement == "completed" ? 0 : 1,
                handler.Paths.Count(path => path == $"/api/intelligence/work/{workId:D}"));
        }
        finally
        {
            stream.Release.TrySetResult();
            await turn.WaitAsync(HangGuard);
        }
    }

    [Theory]
    [InlineData("stopped", true)]
    [InlineData("pending", true)]
    [InlineData("stopped", false)]
    [InlineData("pending", false)]
    [InlineData("interrupted", false)]
    public async Task Stop_preserves_the_confirmed_outcome_when_stream_and_status_finish_in_either_order(
        string finalState, bool settlesBeforeStream)
    {
        Guid workId = Guid.NewGuid();

        string workPath = $"/api/intelligence/work/{workId:D}";

        string detail = finalState == "pending" ? "Remote termination is unconfirmed." : "Reply saved; correction held.";

        string expectedStatus = finalState switch
        {
            "stopped" => $"Work stopped. {detail}",
            "interrupted" => $"Work was interrupted. {detail}",
            _ => $"Stop pending. {detail}",
        };

        TaskCompletionSource readingStatus = NewSignal();

        TaskCompletionSource settle = NewSignal();

        using HeldStream stream = new($$"""
            {"type":"workMessage","message":"Correction held.","workMessage":{"workId":"{{workId:D}}","messageId":"{{Guid.NewGuid():D}}","order":1,"state":"held"} }
            {"type":"error","message":"{{expectedStatus}}","data":"Hub.InferenceStopped"}
            """);

        using Handler handler = new(async (request, token) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/intelligence/ping-stream")
            {
                HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(stream) };
                response.Headers.Add("X-Arcanum-Work-Id", workId.ToString("D"));

                return response;
            }

            if (path == $"{workPath}/stop")
                return settlesBeforeStream ? FinalStatus() : WorkStatus(workId, "stopRequested");

            if (path == workPath)
            {
                readingStatus.TrySetResult();
                await settle.Task.WaitAsync(token);

                return FinalStatus();
            }

            return DefaultResponse(request);
        });

        await using Harness h = new(handler);

        Task turn = h.Submit("stop while a correction is held");

        Task? stop = null;
        try
        {
            await stream.Reading.Task.WaitAsync(HangGuard);

            stop = h.StopAsync();

            if (settlesBeforeStream)
            {
                await stop.WaitAsync(HangGuard);

                Assert.Contains(expectedStatus, h.State.StopStatus, StringComparison.Ordinal);
                Assert.DoesNotContain(workPath, handler.Paths);
            }
            else
            {
                await readingStatus.Task.WaitAsync(HangGuard);
            }

            stream.Release.TrySetResult();
            await stream.EndOfStream.Task.WaitAsync(HangGuard);

            settle.TrySetResult();
            await Task.WhenAll(stop, turn).WaitAsync(HangGuard);

            Assert.False(h.State.Generating);
            Assert.Equal(expectedStatus, h.State.FooterHint);
        }
        finally
        {
            stream.Release.TrySetResult();
            settle.TrySetResult();
            await Task.WhenAll(turn, stop ?? Task.CompletedTask).WaitAsync(HangGuard);
        }

        HttpResponseMessage FinalStatus() => new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""{"isSuccess":true,"data":{"workId":"{{workId:D}}","startedAt":"{{Epoch:O}}","state":"{{finalState}}","stopDetail":"{{detail}}"} }""",
                Encoding.UTF8, "application/json"),
        };
    }

    private static HttpResponseMessage WorkStatus(Guid workId, string state) =>
        Json(new ApiResponse<InferenceWorkStatusDto>(new(workId, null, Epoch, state), true, null),
            ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto);

    private sealed class HeldStream(
        string frame = """{"type":"error","message":"The inference was stopped by the operator.","data":"Hub.InferenceStopped"}""")
        : MemoryStream(Encoding.UTF8.GetBytes(frame))
    {
        public TaskCompletionSource Reading { get; } = NewSignal();

        public TaskCompletionSource Release { get; } = NewSignal();

        public TaskCompletionSource EndOfStream { get; } = NewSignal();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();

            await Release.Task.WaitAsync(cancellationToken);

            int count = await base.ReadAsync(buffer, cancellationToken);

            if (count == 0) EndOfStream.TrySetResult();

            return count;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completing_or_cancelling_a_pending_stream_releases_turn_ownership(bool cancelInvocation)
    {
        TaskCompletionSource entered = NewSignal();
        TaskCompletionSource release = NewSignal();
        using Handler handler = new(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("intelligence", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }

            return DefaultResponse(request);
        });
        await using Harness h = new(handler);
        Task turn = h.Submit("finishing during exit");
        await entered.Task.WaitAsync(HangGuard);
        if (cancelInvocation) h.Cancellation.Cancel();
        release.TrySetResult();
        await turn.WaitAsync(HangGuard);
        Assert.False(h.State.Generating);
        Assert.Null(h.State.TurnCts);
        Assert.DoesNotContain(h.Logger.Entries, static entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HttpResponseMessage Json<T>(T value, JsonTypeInfo<T> type) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, type)),
    };

    private static HttpResponseMessage DefaultResponse(HttpRequestMessage request)
    {
        string path = request.RequestUri!.AbsolutePath;
        if (path.Contains("intelligence", StringComparison.Ordinal))
        {
            string frame = JsonSerializer.Serialize(new IntelligenceEvent(IntelligenceEventType.Result, "done", "done"),
                ArcanumJsonContext.Default.IntelligenceEvent);
            return new(HttpStatusCode.OK) { Content = new StringContent(frame + "\n", Encoding.UTF8, "application/x-ndjson") };
        }

        if (path.EndsWith("/entries", StringComparison.Ordinal))
        {
            return Json(new ApiResponse<EntryDto[]>([], true, null), ArcanumJsonContext.Default.ApiResponseEntryDtoArray);
        }

        if (path == "/api/sessions")
        {
            return Json(new ApiResponse<SessionQueryResult>(new([], null, false), true, null), ArcanumJsonContext.Default.ApiResponseSessionQueryResult);
        }

        return new(HttpStatusCode.NotFound);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;

        private readonly CommandCenterWorkControl _control;

        private readonly ChannelWriter<CommandCenterUiUpdate> _updates = Channel.CreateUnbounded<CommandCenterUiUpdate>().Writer;

        internal CommandCenterState State { get; } = new(new SessionLogBuffer());

        internal CancellationTokenSource Cancellation { get; } = new();

        internal TestCapturingLogger<CommandCenterChatRunner> Logger { get; } = new();

        internal CommandCenterWorkMessageDraft? Acknowledged { get; private set; }

        internal Harness(Handler handler)
        {
            ServiceCollection services = new();

            CliApplicationFactory.ConfigureCliServices(services, new ConfigurationManager());

            ArcanumApiClient client = new(new Factory(handler), ArcanumApiCredentialLeaseTestFactory.Create("test-key"));

            services.AddSingleton(client);

            services.AddSingleton<ILogger<CommandCenterChatRunner>>(Logger);

            services.AddSingleton<ILastSessionStore>(new LastSessionStore());

            _provider = services.BuildServiceProvider();

            _control = new(client, _provider.GetRequiredService<IOptionsMonitor<ArcanumSettings>>(), TimeProvider.System, Logger);
        }

        internal Task StopAsync() =>
            _control.StopTurnAsync(State, State.CaptureTurnStop()!.Value, _updates, Cancellation.Token);

        internal Task SendAsync(string text) =>
            _control.SubmitWorkMessageAsync(text, text, State, _updates, status => State.FooterHint = status,
                (draft, _) => Acknowledged = draft, Cancellation.Token);

        internal async Task Submit(string text)
        {
            Assert.True(State.TryBeginTurn());

            CancellationTokenSource owner = CancellationTokenSource.CreateLinkedTokenSource(Cancellation.Token);

            State.TurnCts = owner;

            try
            {
                await _provider.GetRequiredService<CommandCenterChatRunner>().RunTurnAsync(text, State, _updates, owner.Token);

                await State.FinishTurnResponse(owner).WaitAsync(owner.Token);
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested)
            {
                // A repeated Stop detaches this client before the host's response arrives.
            }
            finally
            {
                State.EndTurn(owner);
            }
        }

        public async ValueTask DisposeAsync()
        {
            Cancellation.Cancel();

            await _provider.DisposeAsync();

            Cancellation.Dispose();
        }
    }

    private sealed class LastSessionStore : ILastSessionStore
    {
        public Guid? GetLastSessionId() => null;
        public Task<ArcanumClientMutationResult<CliContextDocument>> SaveSessionIdAsync(Guid id,
            Func<Guid, CancellationToken, Task<Result<bool>>> revalidateAsync, CancellationToken cancellationToken) =>
            Task.FromResult(ArcanumClientMutationResult<CliContextDocument>.Completed(CliContextDocument.Empty with { SessionId = id }));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://localhost:5001/"),
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        internal ConcurrentQueue<string> Paths { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Enqueue(request.RequestUri!.AbsolutePath);
            return respond(request, cancellationToken);
        }
    }
}

public sealed partial class CommandCenterInlineChatTests
{
    [Fact]
    public async Task Queued_session_page_keys_advance_one_cursor_at_a_time_and_retrace_each_step()
    {
        DateTimeOffset first = DateTimeOffset.UnixEpoch.AddDays(10);

        ConcurrentQueue<DateTimeOffset> cursors = new();

        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using HostApi api = new()
        {
            Intercept = async (request, token) =>
            {
                if (request.RequestUri!.AbsolutePath != "/api/sessions")
                {
                    return null;
                }

                DateTimeOffset next = first;

                if (System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["beforeUpdatedAt"] is { } value)
                {
                    DateTimeOffset cursor = DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

                    cursors.Enqueue(cursor);

                    entered.TrySetResult();

                    await release.Task.WaitAsync(token);

                    next = cursor.AddDays(-1);
                }

                return MenuResult($$"""{"summaries":[],"nextBeforeUpdatedAt":"{{next:O}}","hasMore":true}""");
            },
        };

        // Open Sessions, request two older and two newer pages, then dismiss and quit.
        Terminal terminal = new(12, "\u000f\e[6;5~\e[6;5~\e[5;5~\e[5;5~\u0011\u0011");

        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));

        Task<int> launch = LaunchAsync(api, terminal, cancellationToken: limit.Token);

        try
        {
            await entered.Task.WaitAsync(limit.Token);

            Assert.Equal(first, Assert.Single(cursors));

            Assert.False(launch.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(0, await launch);

        Assert.Equal([first, first.AddDays(-1), first], cursors.ToArray());

        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Queued_submit_waits_for_resume_then_uses_the_committed_destination()
    {
        Guid destination = Guid.NewGuid();

        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using HostApi api = new()
        {
            Intercept = async (request, token) =>
            {
                string path = request.RequestUri!.AbsolutePath;

                if (path == $"/api/sessions/{destination:D}")
                {
                    entered.TrySetResult();

                    await release.Task.WaitAsync(token);

                    return MenuResult($$"""{"id":"{{destination}}","title":"Destination","status":"Active"}""");
                }

                if (path == $"/api/sessions/{destination:D}/entries")
                {
                    return MenuResult("[]");
                }

                return path == "/api/sessions" ? MenuResult("""{"summaries":[],"hasMore":false}""") : null;
            },
        };

        Terminal terminal = new(12, $"/resume {destination:D}\nmessage for destination\n\u0011");

        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));

        Task<int> launch = LaunchAsync(api, terminal, resume: true, cancellationToken: limit.Token);

        try
        {
            await entered.Task.WaitAsync(limit.Token);

            Assert.Empty(api.Requests);

            Assert.False(launch.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(0, await launch);

        var request = Assert.Single(api.Requests);

        Assert.Equal(destination, request.SessionId);

        Assert.Equal("message for destination", request.Prompt);
    }

    [Fact]
    public async Task Session_and_paging_shortcuts_during_generation_leave_the_draft_in_the_composer()
    {
        ActiveChat chat = new();

        chat.Event(Token("working"));

        chat.On("Arcanum › working", () => chat.Type("\u000f\e[5;5~\e[6;5~draft"));

        chat.When(t => t.CaretRow == "You › draft" && t.Busy, chat.Finish);

        chat.When(t => !t.Busy && t.CaretRow == "You › draft", () => chat.Type("\u0015"));

        Terminal terminal = await chat.RunAsync();

        Assert.Empty(chat.Controls);

        Assert.DoesNotContain("Older saved entries", terminal.Transcript);

        Assert.DoesNotContain("Newest saved entries", terminal.Transcript);
    }
}
