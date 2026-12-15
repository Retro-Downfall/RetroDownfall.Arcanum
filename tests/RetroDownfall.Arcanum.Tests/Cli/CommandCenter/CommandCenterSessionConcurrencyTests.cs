using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Cli.CommandCenter;
using RetroDownfall.Arcanum.Cli.Infrastructure;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Coordination;
using RetroDownfall.Arcanum.Tests.Support;
using Terminal.Gui.App;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed class CommandCenterSessionConcurrencyTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(15);
    private static readonly DateTimeOffset Epoch = new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Overlapping_session_pages_advance_distinct_cursors_and_history_steps()
    {
        TaskCompletionSource entered = NewSignal();
        TaskCompletionSource release = NewSignal();
        ConcurrentQueue<DateTimeOffset?> cursors = new();
        using Handler handler = new(async (request, token) =>
        {
            string? cursorText = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["beforeUpdatedAt"];
            DateTimeOffset cursor = DateTimeOffset.Parse(cursorText!, System.Globalization.CultureInfo.InvariantCulture);
            cursors.Enqueue(cursor);
            if (cursors.Count == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }

            return Json(new ApiResponse<SessionQueryResult>(new([], cursor.AddDays(-1), true), true, null),
                ArcanumJsonContext.Default.ApiResponseSessionQueryResult);
        });
        await using Harness h = new(handler);
        h.State.NextSessionPageBeforeUpdatedAt = Epoch;
        Task first = h.Dispatch(CommandCenterAction.LoadOlderSessionPage);
        await entered.Task.WaitAsync(HangGuard);
        Task second = h.Dispatch(CommandCenterAction.LoadOlderSessionPage);
        try
        {
            Assert.Single(cursors);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(HangGuard);
        }
        Assert.Equal(new DateTimeOffset?[] { Epoch, Epoch.AddDays(-1) }, cursors.ToArray());
        Assert.Equal(new DateTimeOffset?[] { null, Epoch }, h.State.SessionPageHistory);
        Assert.Equal(Epoch.AddDays(-1), h.State.SessionPageBeforeUpdatedAt);
    }

    [Theory]
    [InlineData((int)CommandCenterAction.LoadOlderSessionPage)]
    [InlineData((int)CommandCenterAction.LoadNewerSessionPage)]
    [InlineData((int)CommandCenterAction.LoadOlderTranscriptPage)]
    [InlineData((int)CommandCenterAction.LoadNewerTranscriptPage)]
    public async Task Page_actions_wait_for_the_shared_gate_and_cancel_without_mutating(int actionValue)
    {
        CommandCenterAction action = (CommandCenterAction)actionValue;
        using Handler handler = new((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)));
        await using Harness h = new(handler);
        h.State.ApplySessionMeta(Guid.NewGuid(), "Current", "Active", 1);
        h.State.NextSessionPageBeforeUpdatedAt = Epoch;
        h.State.SessionPageHistory.Add(null);
        h.State.LoadedTranscriptEntries = [new(Guid.NewGuid(), h.State.SessionId!.Value, "user", "entry", null, null, Epoch)];
        h.State.HasOlderTranscriptEntries = true;
        h.State.HasNewerTranscriptEntries = true;
        TaskCompletionSource release = NewSignal();
        Task holder = h.Host.RunGatedAsync(h.State, h.Ui.Writer, CancellationToken.None, () => release.Task);
        Task page = h.Dispatch(action);
        try
        {
            Assert.Empty(handler.Paths);
            Assert.False(page.IsCompleted);
            h.Cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => page.WaitAsync(HangGuard));
        }
        finally
        {
            release.TrySetResult();
            await holder.WaitAsync(HangGuard);
            try { await page.WaitAsync(HangGuard); } catch (OperationCanceledException) { }
        }
        Assert.Single(h.State.SessionPageHistory);
        Assert.Equal("entry", Assert.Single(h.State.LoadedTranscriptEntries).Content);
    }

    [Fact]
    public async Task Queued_transcript_resume_uses_the_original_focus_and_session_link()
    {
        Guid sidebarSession = Guid.NewGuid();

        Guid transcriptSession = Guid.NewGuid();

        using Handler handler = new((request, _) =>
        {
            if (Guid.TryParse(request.RequestUri!.Segments[^1], out Guid sessionId))
            {
                return Task.FromResult(Json(new ApiResponse<SessionDetailDto>(
                    new(sessionId, null, "Destination", "Active", 0, Epoch, Epoch, null, 0), true, null),
                    ArcanumJsonContext.Default.ApiResponseSessionDetailDto));
            }

            return Task.FromResult(DefaultResponse(request));
        });

        await using Harness h = new(handler);

        h.State.Sessions = [new(sidebarSession, "Sidebar", "Active", Epoch, 0)];

        h.State.FocusRegion = CommandCenterFocusRegion.Transcript;

        h.State.Log.Append(SessionLogEntryKind.Status, transcriptSession.ToString("D"));

        h.Window.ApplyState(h.State, forceFollowTail: true);

        TaskCompletionSource release = NewSignal();

        Task holder = h.Host.RunGatedAsync(h.State, h.Ui.Writer, CancellationToken.None, () => release.Task);

        Task resume = h.Dispatch(CommandCenterAction.ResumeSelectedSession);

        h.State.FocusRegion = CommandCenterFocusRegion.Composer;

        release.TrySetResult();

        await Task.WhenAll(holder, resume).WaitAsync(HangGuard);

        Assert.Equal(transcriptSession, h.State.SessionId);

        Assert.DoesNotContain($"/api/sessions/{sidebarSession:D}", handler.Paths);
    }

    [Fact]
    public async Task Submit_during_gated_resume_is_refused_without_sending_or_clearing_intent()
    {
        Guid source = Guid.NewGuid();
        Guid destination = Guid.NewGuid();
        TaskCompletionSource entered = NewSignal();
        TaskCompletionSource release = NewSignal();
        using Handler handler = new(async (request, token) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith(destination.ToString("D"), StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return Json(new ApiResponse<SessionDetailDto>(new(destination, null, "Destination", "Active", 0, Epoch, Epoch, null, 0), true, null),
                    ArcanumJsonContext.Default.ApiResponseSessionDetailDto);
            }

            return DefaultResponse(request);
        });
        await using Harness h = new(handler);
        h.State.ApplySessionMeta(source, "Source", "Active", 0);
        Guid attachment = Guid.NewGuid();
        h.State.StageAttachmentReference(attachment);
        h.Window.Input.Text = "message for destination";
        Task resume = h.Host.RunGatedAsync(h.State, h.Ui.Writer, CancellationToken.None,
            async () => Assert.Equal(SessionResumeOutcome.Success,
                (await h.Workspace.ResumeSessionAsync(h.State, destination, CancellationToken.None)).Outcome));
        await entered.Task.WaitAsync(HangGuard);
        try
        {
            await h.Submit("message for destination").WaitAsync(HangGuard);
            h.Pump();
            Assert.DoesNotContain(handler.Paths, static p => p.Contains("intelligence", StringComparison.Ordinal));
            Assert.Equal("message for destination", h.Window.Input.Text);
            Assert.Equal(attachment, Assert.Single(h.State.StagedAttachmentReferences));
            Assert.False(h.State.Generating);
        }
        finally
        {
            release.TrySetResult();
            await resume.WaitAsync(HangGuard);
        }
        Assert.Equal(destination, h.State.SessionId);
    }

    [Theory]
    [InlineData((int)CommandCenterFocusRegion.Composer, (int)CommandCenterOverlayKind.CommandPalette)]
    [InlineData((int)CommandCenterFocusRegion.Sessions, (int)CommandCenterOverlayKind.None)]
    [InlineData((int)CommandCenterFocusRegion.Transcript, (int)CommandCenterOverlayKind.None)]
    [InlineData((int)CommandCenterFocusRegion.Composer, (int)CommandCenterOverlayKind.None)]
    public async Task Turn_completion_preserves_the_operators_current_focus(
        int focusValue, int overlayValue)
    {
        CommandCenterFocusRegion focus = (CommandCenterFocusRegion)focusValue;
        CommandCenterOverlayKind overlay = (CommandCenterOverlayKind)overlayValue;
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
        h.State.FocusRegion = CommandCenterFocusRegion.Composer;
        h.Window.FocusInput();
        Task turn = h.Submit("hello");
        await entered.Task.WaitAsync(HangGuard);
        h.Pump();
        if (overlay == CommandCenterOverlayKind.CommandPalette)
        {
            CommandCenterHost.OpenPaletteNow(h.State, h.Window, CommandPaletteMode.Actions, string.Empty);
        }
        else
        {
            h.State.FocusRegion = focus;
            if (focus == CommandCenterFocusRegion.Transcript) h.Window.FocusLog();
        }
        CommandCenterFocusRegion expected = h.State.FocusRegion;
        release.TrySetResult();
        await turn.WaitAsync(HangGuard);
        h.Pump();
        Assert.Equal(overlay, h.State.Overlay);
        Assert.Equal(expected, h.State.FocusRegion);
        if (overlay == CommandCenterOverlayKind.CommandPalette)
        {
            Assert.True(h.Window.OverlayFilter.HasFocus);
            Assert.False(h.Window.Input.HasFocus);
        }
        Assert.False(h.State.Generating);
        Assert.Null(h.State.TurnCts);
    }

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
        h.Pump();
        h.Window.Input.Text = "second";
        try
        {
            await h.Submit("second").WaitAsync(HangGuard);
            h.Pump();
            Assert.Equal("second", h.Window.Input.Text);
            Assert.Single(handler.Paths, static p => p.Contains("intelligence", StringComparison.Ordinal));
            Assert.True(h.State.Generating);
            Task stop = h.Dispatch(CommandCenterAction.CancelTurn);

            await discovering.Task.WaitAsync(HangGuard);

            if (holdDiscovery)
            {
                Assert.False(stop.IsCompleted);
                Assert.Contains("Requesting Stop", h.State.FormatHeaderText(includeModel: false), StringComparison.Ordinal);
                await h.Dispatch(CommandCenterAction.CancelTurn).WaitAsync(HangGuard);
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

            h.Pump();

            h.Window.SetComposerText(draft);

            h.State.StageAttachmentPath(path);

            h.State.StageAttachmentReference(reference);

            await h.Submit(draft).WaitAsync(HangGuard);

            h.Pump();

            string originalWire = Assert.Single(sent);

            using (JsonDocument json = JsonDocument.Parse(originalWire))
            {
                Assert.NotEqual(Guid.Empty, json.RootElement.GetProperty("messageId").GetGuid());

                JsonElement input = json.RootElement.GetProperty("input");

                Assert.StartsWith(draft, input.GetProperty("prompt").GetString(), StringComparison.Ordinal);

                Assert.Equal(reference, input.GetProperty("attachmentReferences")[0].GetGuid());

                Assert.Equal("snapshot at send time", input.GetProperty("attachedFiles")[0].GetProperty("content").GetString());
            }

            Assert.Equal(draft, h.Window.GetComposerText());

            Assert.Equal(path, Assert.Single(h.State.StagedAttachmentPaths));

            Assert.Equal(reference, Assert.Single(h.State.StagedAttachmentReferences));

            Assert.Contains("unconfirmed", h.State.FooterHint, StringComparison.OrdinalIgnoreCase);

            workspace.WriteFile("notes.txt", "a later change must not be sent under the same message ID");

            await h.Submit(draft).WaitAsync(HangGuard);

            h.Pump();

            Assert.Equal(new[] { originalWire, originalWire }, sent.ToArray());

            Assert.Empty(h.Window.GetComposerText());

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
    public async Task Busy_send_leaves_edits_and_attachments_made_before_the_host_reply(bool accepted)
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

            h.Pump();

            h.Window.SetComposerText("first correction");

            h.State.StageAttachmentReference(firstAttachment);

            pickUp = h.Submit("first correction");

            await Task.WhenAny(pickUp, messageRead.Task).WaitAsync(HangGuard);

            Assert.True(messageRead.Task.IsCompleted, "The busy send did not reach the host.");

            h.Window.SetComposerText("edited draft");

            h.State.StageAttachmentReference(laterAttachment);

            release.TrySetResult();

            await pickUp.WaitAsync(HangGuard);

            h.Pump();

            Assert.Equal("edited draft", h.Window.GetComposerText());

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

        h.Pump();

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

            stop = h.Dispatch(CommandCenterAction.CancelTurn);

            await Task.WhenAny(stop, stopEntered.Task).WaitAsync(HangGuard);

            Assert.True(stopEntered.Task.IsCompleted, "The Cancel action sent no exact host Stop request.");

            Assert.False(stop.IsCompleted);

            CancellationTokenSource firstOwner = Assert.IsAssignableFrom<CancellationTokenSource>(h.State.TurnCts);

            Assert.False(firstOwner.IsCancellationRequested);

            await h.Dispatch(CommandCenterAction.NoOp).WaitAsync(HangGuard);

            await h.Dispatch(CommandCenterAction.CancelTurn).WaitAsync(HangGuard);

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

            await h.Dispatch(CommandCenterAction.CancelTurn).WaitAsync(HangGuard);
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

            stop = h.Dispatch(CommandCenterAction.CancelTurn);
            await Task.WhenAny(stop, readingSettlement.Task).WaitAsync(HangGuard);

            Assert.True(readingSettlement.Task.IsCompleted, "The Stop acknowledgement must be followed by an exact status read.");
            Assert.Contains("Stop requested", h.State.FormatHeaderText(includeModel: false), StringComparison.Ordinal);

            stream.Release.TrySetResult();
            await stream.EndOfStream.Task.WaitAsync(HangGuard);

            Assert.True(h.State.Generating);
            Assert.Contains("Stop requested", h.State.FormatHeaderText(includeModel: false), StringComparison.Ordinal);

            settle.TrySetResult();
            await Task.WhenAll(stop, turn).WaitAsync(HangGuard);

            Assert.False(h.State.Generating);
            Assert.DoesNotContain("Stop requested", h.State.FormatHeaderText(includeModel: false), StringComparison.Ordinal);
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

            await h.Dispatch(CommandCenterAction.CancelTurn).WaitAsync(HangGuard);

            Assert.False(owner.IsCancellationRequested);
            Assert.Contains(expectedStatus, h.State.FormatHeaderText(includeModel: false), StringComparison.Ordinal);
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

            stop = h.Dispatch(CommandCenterAction.CancelTurn);

            if (settlesBeforeStream)
            {
                await stop.WaitAsync(HangGuard);

                Assert.Contains(expectedStatus, h.State.FormatHeaderText(includeModel: false), StringComparison.Ordinal);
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
    [InlineData((int)CommandCenterAction.LoadOlderSessionPage)]
    [InlineData((int)CommandCenterAction.LoadNewerSessionPage)]
    [InlineData((int)CommandCenterAction.LoadOlderTranscriptPage)]
    [InlineData((int)CommandCenterAction.LoadNewerTranscriptPage)]
    public async Task Paging_while_generating_is_refused_and_releases_the_action_gate(int actionValue)
    {
        using Handler handler = new((request, _) => Task.FromResult(DefaultResponse(request)));
        await using Harness h = new(handler);
        Assert.True(h.State.TryBeginTurn());
        await h.Dispatch((CommandCenterAction)actionValue).WaitAsync(HangGuard);
        Assert.Empty(handler.Paths);
        Assert.Contains("active turn", h.State.FooterHint, StringComparison.Ordinal);
        bool ran = false;
        await h.Host.RunGatedAsync(h.State, h.Ui.Writer, CancellationToken.None, () =>
        {
            ran = true;
            return Task.CompletedTask;
        }).WaitAsync(HangGuard);
        Assert.True(ran);
        h.State.EndTurn();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_ui_during_a_turn_does_not_fault_submit_or_leak_turn_ownership(bool cancelInvocation)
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
        h.Ui.Writer.TryComplete();
        if (cancelInvocation) h.Cancellation.Cancel();
        release.TrySetResult();
        await turn.WaitAsync(HangGuard);
        Assert.False(h.State.Generating);
        Assert.Null(h.State.TurnCts);
        Assert.DoesNotContain(h.Logger.Entries, static entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Fact]
    public async Task Duplicate_submit_after_ui_closes_is_still_a_nonthrowing_refusal()
    {
        using Handler handler = new((request, _) => Task.FromResult(DefaultResponse(request)));
        await using Harness h = new(handler);
        Assert.True(h.State.TryBeginTurn());
        h.Window.Input.Text = "keep this";
        h.Ui.Writer.TryComplete();
        await h.Submit("keep this").WaitAsync(HangGuard);
        Assert.Empty(handler.Paths);
        Assert.Equal("keep this", h.Window.Input.Text);
        Assert.True(h.State.Generating);
        h.State.EndTurn();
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
        internal CommandCenterState State { get; } = new(new SessionLogBuffer());
        internal Channel<CommandCenterUiUpdate> Ui { get; } = Channel.CreateUnbounded<CommandCenterUiUpdate>();
        internal CancellationTokenSource Cancellation { get; } = new();
        internal CommandCenterWindow Window { get; } = new();
        internal IApplication App { get; } = Application.Create().Init("ansi");
        internal CommandCenterHost Host { get; }

        internal TestCapturingLogger<CommandCenterHost> Logger { get; } = new();
        internal SessionWorkspaceService Workspace => _provider.GetRequiredService<SessionWorkspaceService>();

        internal Harness(Handler handler)
        {
            ServiceCollection services = new();
            CliApplicationFactory.ConfigureCliServices(services, new ConfigurationManager());
            services.RemoveAll<Microsoft.Extensions.Logging.ILogger<CommandCenterHost>>();
            services.AddSingleton<Microsoft.Extensions.Logging.ILogger<CommandCenterHost>>(Logger);
            services.RemoveAll<ArcanumApiClient>();
            services.AddSingleton(new ArcanumApiClient(new Factory(handler), ArcanumApiCredentialLeaseTestFactory.Create("test-key")));
            services.RemoveAll<ILastSessionStore>();
            services.AddSingleton<ILastSessionStore>(new LastSessionStore());
            _provider = services.BuildServiceProvider();
            Host = (CommandCenterHost)_provider.GetRequiredService<ICommandCenterHost>();
            Window.ApplyAbsoluteLayout(120, 40);
        }

        internal Task Dispatch(CommandCenterAction action) => (Task)typeof(CommandCenterHost)
            .GetMethod("DispatchActionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Host, [action, State, Ui.Writer, App, Window, Cancellation, (Action)(() => throw new InvalidOperationException("Unexpected submit."))])!;
        internal Task Submit(string text) => (Task)typeof(CommandCenterHost)
            .GetMethod("HandleSubmitAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Host, [text, State, Ui.Writer, App, Window, Cancellation])!;
        internal void Pump() => App.TimedEvents!.RunTimers();
        public async ValueTask DisposeAsync()
        {
            Cancellation.Cancel();
            await _provider.DisposeAsync();
            Window.Dispose();
            App.Dispose();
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
