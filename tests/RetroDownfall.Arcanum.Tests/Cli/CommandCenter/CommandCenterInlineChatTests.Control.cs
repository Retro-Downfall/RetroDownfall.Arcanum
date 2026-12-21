using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed partial class CommandCenterInlineChatTests
{
    // Exercise the real input pump against an open stream. Each action waits for
    // what a user can see or what the host received, never a fixed sleep.
    private sealed class ActiveChat
    {
        private readonly Pipe _stream = new();

        private readonly Queue<ConsoleKeyInfo> _keys = new("first\r".Select(Key));

        private readonly Queue<(Func<Terminal, bool> Ready, Action Act)> _steps = [];

        private int _pingCount;

        public Guid WorkId { get; } = Guid.NewGuid();

        public string WorkPath => $"/api/intelligence/work/{WorkId:D}";

        public ConcurrentQueue<string> Messages { get; } = new();

        public ConcurrentQueue<string> Answers { get; } = new();

        public ConcurrentQueue<string> Controls { get; } = new();

        public TaskCompletionSource Headers { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Guid? BindSession { get; init; }

        public TaskCompletionSource Reconciling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool DelayHeaders { get; init; }

        public bool AnswerExpired { get; init; }

        public Func<InferenceWorkMessageRequest, Task<HttpResponseMessage>>? OnMessage { get; set; }

        public Func<string, Task<HttpResponseMessage>>? OnControl { get; set; }

        public Guid SubmissionId { get; private set; }

        public void When(Func<Terminal, bool> ready, Action act) => _steps.Enqueue((ready, act));

        public void On(string text, Action act) => When(t => t.Transcript.Contains(text, StringComparison.Ordinal), act);

        public void Type(string text)
        {
            foreach (char c in text)
            {
                _keys.Enqueue(Key(c));
            }
        }

        public void Event(IntelligenceEvent value) =>
            _stream.Writer.WriteAsync(Encoding.UTF8.GetBytes(Frame(value))).GetAwaiter().GetResult();

        public void Disconnect() => _stream.Writer.Complete();

        public void Finish()
        {
            Event(new(IntelligenceEventType.Result, "done"));

            _stream.Writer.Complete();
        }

        public static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        public HttpResponseMessage Status(string status) =>
            Json($$"""{"isSuccess":true,"data":{"workId":"{{WorkId}}","state":"{{status}}"} }""");

        public HttpResponseMessage Receipt(Guid messageId, string status) =>
            Json($$"""{"isSuccess":true,"data":{"workId":"{{WorkId}}","messageId":"{{messageId}}","state":"{{status}}","order":1} }""");

        private async Task<HttpResponseMessage?> HandleAsync(HttpRequestMessage request, CancellationToken token)
        {
            string path = request.RequestUri!.AbsolutePath;

            if (path == "/api/intelligence/ping-stream" && Interlocked.Increment(ref _pingCount) == 1)
            {
                SubmissionId = Guid.Parse(request.Headers.GetValues("X-Arcanum-Submission-Id").Single());

                Started.TrySetResult();

                if (DelayHeaders)
                {
                    await Headers.Task.WaitAsync(token);
                }

                HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new StreamContent(_stream.Reader.AsStream()) };

                response.Headers.Add("X-Arcanum-Work-Id", WorkId.ToString("D"));

                return response;
            }

            if (BindSession is not null && path.EndsWith("/entries", StringComparison.Ordinal))
            {
                Reconciling.TrySetResult();

                await Release.Task.WaitAsync(token);
            }

            if (path == "/api/intelligence/human-response")
            {
                Answers.Enqueue(await request.Content!.ReadAsStringAsync(token));

                if (AnswerExpired)
                {
                    HttpResponseMessage expired = Json(JsonSerializer.Serialize(
                        new ApiResponse<bool>(false, false, new Error(ErrorCodes.Intelligence.HumanPromptNotFound, "gone")),
                        ArcanumJsonContext.Default.ApiResponseBoolean));

                    expired.StatusCode = HttpStatusCode.NotFound;

                    return expired;
                }

                return Json("""{"isSuccess":true,"data":true}""");
            }

            if (!path.StartsWith("/api/intelligence/work", StringComparison.Ordinal))
            {
                return null;
            }

            Controls.Enqueue(request.Method + " " + path);

            if (path == WorkPath + "/messages" && request.Method == HttpMethod.Post)
            {
                string wire = await request.Content!.ReadAsStringAsync(token);

                Messages.Enqueue(wire);

                InferenceWorkMessageRequest input = JsonSerializer.Deserialize(wire, ArcanumJsonContext.Default.InferenceWorkMessageRequest)!;

                return await OnMessage!(input);
            }

            return OnControl is null ? new(HttpStatusCode.NotFound) : await OnControl(path);
        }

        public async Task<Terminal> RunAsync(int width = 80, bool quit = true, string? nextPrompt = null)
        {
            using HostApi api = new() { Intercept = HandleAsync, SessionId = BindSession ?? Guid.NewGuid() };

            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));

            if (quit)
            {
                When(t => !t.Busy && t.Transcript.Contains("Enter send", StringComparison.Ordinal), () => Type("/quit\r"));
            }

            int total = _steps.Count;

            Terminal terminal = new(12, "")
            {
                ResizeOnLaunch = width,
                Next = _keys.Dequeue,
                Available = t =>
                {
                    if (_keys.Count == 0 && _steps.TryPeek(out var step) && step.Ready(t))
                    {
                        _steps.Dequeue().Act();
                    }

                    return _keys.Count > 0;
                },
            };

            int code;

            try
            {
                code = await LaunchAsync(api, terminal, cancellationToken: timeout.Token);
            }
            finally
            {
                Release.TrySetResult();

                Headers.TrySetResult();

                await _stream.Writer.CompleteAsync();
            }

            Assert.True(code == 0 && _steps.Count == 0,
                $"Exit {code} after {total - _steps.Count}/{total} steps\n{terminal.Transcript}");

            Assert.Equal(nextPrompt is null ? Array.Empty<string>() : [nextPrompt], api.Requests.Select(r => r.Prompt));

            Assert.DoesNotContain("────", terminal.Transcript);

            Assert.DoesNotContain("Enter steer", terminal.Transcript);

            return terminal;
        }
    }

    [Fact]
    public async Task Steering_acknowledges_the_exact_snapshot_and_preserves_newer_edits()
    {
        ActiveChat chat = new();

        chat.OnMessage = async input =>
        {
            await chat.Release.Task;

            return chat.Receipt(input.MessageId, "consumed");
        };

        chat.Event(Token("original"));

        chat.On("Arcanum › original", () => chat.Type("look here\r"));

        chat.When(t => chat.Messages.Count == 1 && t.Transcript.Contains("Sending", StringComparison.Ordinal),
            () => chat.Type(" instead"));

        chat.When(t => t.CaretRow == "You › look here instead", () => chat.Release.TrySetResult());

        chat.On("Message accepted", chat.Finish);

        chat.When(t => !t.Busy && t.CaretRow == "You › look here instead", () => chat.Type("\x15"));

        Terminal terminal = await chat.RunAsync();

        Assert.Equal("POST " + chat.WorkPath + "/messages", Assert.Single(chat.Controls));

        Assert.Equal("look here", JsonSerializer.Deserialize(Assert.Single(chat.Messages),
            ArcanumJsonContext.Default.InferenceWorkMessageRequest)!.Input.Prompt);

        Assert.Contains("Enter steer", terminal.Output.ToString());

        Assert.Contains("Esc", terminal.Output.ToString());

        Assert.Contains("Message accepted", terminal.Transcript);
    }

    [Fact]
    public async Task Lost_receipt_retries_identical_bytes_after_eof_without_starting_another_turn()
    {
        ActiveChat chat = new();

        chat.OnMessage = input => chat.Messages.Count == 1
            ? throw new HttpRequestException("lost receipt")
            : Task.FromResult(chat.Receipt(input.MessageId, "held"));

        chat.Event(Token("working"));

        chat.On("Arcanum › working", () => chat.Type("keep this\r"));

        chat.On("unconfirmed", chat.Finish);

        chat.When(t => !t.Busy && t.CaretRow == "You › keep this", () => chat.Type("\r"));

        chat.On("held", () => chat.Type("\x15"));

        Terminal terminal = await chat.RunAsync();

        Assert.Equal(2, chat.Messages.Count);

        Assert.Equal(chat.Messages.First(), chat.Messages.Last());

        Assert.Contains("held", terminal.Transcript);
    }

    [Fact]
    public async Task Inline_human_questions_appear_only_when_enter_targets_their_prompt()
    {
        ActiveChat chat = new();

        chat.Event(new(IntelligenceEventType.ToolCall, "ask_human", ToolCall: new("first", "ask_human",
            """{"question":"Which file?","promptId":"p1"}""")));

        chat.On("Enter answer", () =>
        {
            chat.Event(new(IntelligenceEventType.ToolCall, "ask_human", ToolCall: new("second", "ask_human",
                """{"question":"Which folder?","promptId":"p2"}""")));

            chat.Event(new(IntelligenceEventType.Status, "Waiting for input"));
        });

        chat.On("Waiting for input", () => chat.Type("notes.txt\r"));

        chat.When(t => chat.Answers.Count == 1 && t.Transcript.Contains("Which folder?", StringComparison.Ordinal)
            && t.Transcript.Contains("Enter answer", StringComparison.Ordinal), () => chat.Type("docs\r"));

        chat.When(t => chat.Answers.Count == 2 && t.Transcript.Contains("Enter steer", StringComparison.Ordinal), chat.Finish);

        Terminal terminal = await chat.RunAsync();

        string text = terminal.Transcript;

        Assert.Equal(1, text.Split("Which file?").Length - 1);

        Assert.Equal(1, text.Split("Which folder?").Length - 1);

        Assert.True(text.IndexOf("Which folder?", StringComparison.Ordinal) > text.IndexOf("Waiting for input", StringComparison.Ordinal), text);

        Assert.Collection(chat.Answers,
            wire => CheckAnswer(wire, "p1", "notes.txt"),
            wire => CheckAnswer(wire, "p2", "docs"));

        static void CheckAnswer(string wire, string promptId, string expected)
        {
            using JsonDocument answer = JsonDocument.Parse(wire);

            Assert.Equal(promptId, answer.RootElement.GetProperty("promptId").GetString());

            Assert.Equal(expected, answer.RootElement.GetProperty("answer").GetString());
        }
    }

    [Theory]
    [InlineData(false, "timed out")]
    [InlineData(true, "expired")]
    public async Task Inline_human_question_expiration_is_visible_after_the_prompt_closes(bool onSubmit, string notice)
    {
        ActiveChat chat = new() { AnswerExpired = onSubmit };

        IntelligenceToolCallEvent call = new("human", "ask_human", """{"question":"Proceed?","promptId":"p1"}""");

        chat.Event(new(IntelligenceEventType.ToolCall, "ask_human", ToolCall: call));

        chat.On("Enter answer", () =>
        {
            if (onSubmit)
            {
                chat.Type("yes\r");
            }
            else
            {
                chat.Event(new(IntelligenceEventType.ToolResult, "ask_human", HumanPromptTimeoutException.DefaultMessage, ToolCall: call));
            }
        });

        chat.On("Enter steer", chat.Finish);

        Terminal terminal = await chat.RunAsync();

        Assert.Equal(onSubmit ? 1 : 0, chat.Answers.Count);

        Assert.Contains(notice, terminal.Transcript, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Answer_owns_enter_and_escape_then_restores_the_correction_and_caret()
    {
        ActiveChat chat = new();

        chat.Event(Token("partial"));

        chat.On("Arcanum › partial", () => chat.Type("draft\e[D"));

        chat.When(t => t.CaretRow == "You › draft" && t.CursorLeft == 10, () =>
            chat.Event(new(IntelligenceEventType.ToolCall, "ask_human", ToolCall: new("human", "ask_human",
                """{"question":"Which file?","promptId":"p1"}"""))));

        chat.On("Enter answer", () => chat.Type("notes\e"));

        chat.When(t => t.CaretRow == "You › notes", () => chat.Type("\x11\nplease\r"));

        chat.When(t => chat.Answers.Count == 1 && t.CaretRow == "You › draft" && t.CursorLeft == 10, chat.Finish);

        chat.When(t => !t.Busy && t.CaretRow == "You › draft", () => chat.Type("\x15"));

        Terminal terminal = await chat.RunAsync(48);

        using JsonDocument answer = JsonDocument.Parse(Assert.Single(chat.Answers));

        Assert.Equal("p1", answer.RootElement.GetProperty("promptId").GetString());

        Assert.Equal("notes\nplease", answer.RootElement.GetProperty("answer").GetString());

        Assert.Empty(chat.Controls);

        Assert.Equal(1, terminal.Transcript.Split("Which file?").Length - 1);

        Assert.DoesNotContain("please", terminal.Transcript);
    }

    [Fact]
    public async Task Stop_during_file_read_preserves_the_partial_and_waits_for_host_settlement()
    {
        ActiveChat chat = new();

        chat.OnControl = async path =>
        {
            if (path == chat.WorkPath + "/stop")
            {
                chat.Event(new(IntelligenceEventType.Error, "Stop received", "Hub.InferenceStopped"));

                return chat.Status("stopRequested");
            }

            await chat.Release.Task;

            return chat.Status("stopped");
        };

        chat.Event(Token("partial"));

        chat.Event(new(IntelligenceEventType.ToolCall, "read_file",
            ToolCall: new("read", "read_file", """{"path":"docs/guide.md"}""")));

        chat.On("Read guide.md", () => chat.Type("draft\e"));

        chat.When(t => chat.Controls.Count == 2 && t.Transcript.Contains("Stop received", StringComparison.Ordinal),
            () => chat.Type(" edited\r"));

        chat.When(t => t.CaretRow == "You › draft edited" && t.Transcript.Contains("Stop requested", StringComparison.Ordinal),
            () =>
            {
                chat.Finish();

                chat.Release.TrySetResult();
            });

        chat.When(t => !t.Busy && t.CaretRow == "You › draft edited", () => chat.Type("\x15"));

        Terminal terminal = await chat.RunAsync();

        Assert.Equal(["POST " + chat.WorkPath + "/stop", "GET " + chat.WorkPath], chat.Controls);

        Assert.Contains("Arcanum › partial", terminal.Transcript);

        Assert.Contains("Work stopped", terminal.Transcript);

        Assert.DoesNotContain("✓", terminal.Transcript);
    }

    [Fact]
    public async Task Matching_stream_and_stop_receipts_are_printed_once()
    {
        ActiveChat chat = new();

        const string message = "Stop pending. Remote termination is unconfirmed.";

        chat.OnControl = _ =>
        {
            chat.Event(new(IntelligenceEventType.Error, message, ErrorCodes.Hub.InferenceStopped));

            chat.Disconnect();

            return Task.FromResult(chat.Status("pending"));
        };

        chat.Event(Token("partial"));

        chat.On("partial", () => chat.Type("\e"));

        Terminal terminal = await chat.RunAsync();

        Assert.Equal(1, terminal.Transcript.Split(message).Length - 1);
    }

    [Fact]
    public async Task Stop_before_headers_discovers_only_the_submitted_work()
    {
        ActiveChat chat = new() { DelayHeaders = true };

        chat.OnControl = path =>
        {
            if (path == "/api/intelligence/work")
            {
                return Task.FromResult(ActiveChat.Json($$"""
                    {"isSuccess":true,"data":[{"workId":"{{Guid.NewGuid()}}","submissionId":"{{Guid.NewGuid()}}","state":"preparing"},
                    {"workId":"{{chat.WorkId}}","submissionId":"{{chat.SubmissionId}}","state":"preparing"}]}
                    """));
            }

            chat.Headers.TrySetResult();

            chat.Finish();

            return Task.FromResult(chat.Status("stopped"));
        };

        chat.When(_ => chat.Started.Task.IsCompleted, () => chat.Type("\x03"));

        Terminal terminal = await chat.RunAsync();

        Assert.Equal(["GET /api/intelligence/work", "POST " + chat.WorkPath + "/stop"], chat.Controls);

        Assert.Contains("Work stopped", terminal.Transcript);
    }

    [Fact]
    public async Task Pending_attachment_is_restored_when_settlement_held_the_correction()
    {
        ActiveChat chat = new();

        string name = $"steer-{Guid.NewGuid():N}.txt";

        await File.WriteAllTextAsync(name, "attachment snapshot");

        try
        {
            Guid messageId = Guid.Empty;

            chat.OnMessage = input =>
            {
                messageId = input.MessageId;

                return Task.FromResult(chat.Receipt(messageId, "pending"));
            };

            chat.OnControl = path => Task.FromResult(path == $"{chat.WorkPath}/messages/{messageId}"
                ? chat.Receipt(messageId, "held") : new HttpResponseMessage(HttpStatusCode.NotFound));

            chat.Event(Token("partial"));

            chat.On("Arcanum › partial", () => chat.Type($"/attach {name}\r"));

            chat.On("Attached 1", () => chat.Type("look here\r"));

            chat.When(t => t.CaretRow == "You › " && t.Transcript.Contains("queued", StringComparison.Ordinal), chat.Finish);

            chat.When(t => !t.Busy && t.CaretRow == "You › look here"
                && t.Transcript.Contains("Attached 1", StringComparison.Ordinal), () => chat.Type("\x15"));

            Terminal terminal = await chat.RunAsync();

            var request = JsonSerializer.Deserialize(Assert.Single(chat.Messages), ArcanumJsonContext.Default.InferenceWorkMessageRequest)!;

            Assert.Equal("attachment snapshot", Assert.Single(request.Input.AttachedFiles!).Content);

            Assert.Contains("held", terminal.Transcript);
        }
        finally
        {
            File.Delete(name);
        }
    }

    [Fact]
    public async Task Steering_racing_completion_retains_refused_input_and_never_auto_submits()
    {
        ActiveChat chat = new();

        chat.OnMessage = async input =>
        {
            await chat.Release.Task;

            return chat.Receipt(input.MessageId, "failed");
        };

        chat.Event(Token("partial"));

        chat.On("Arcanum › partial", () => chat.Type("late correction\r"));

        chat.When(_ => chat.Messages.Count == 1, () =>
        {
            chat.Event(Token(" completed"));

            chat.Finish();
        });

        chat.On("partial completed", () => chat.Release.TrySetResult());

        chat.When(t => !t.Busy && t.CaretRow == "You › late correction", () => chat.Type("\x15"));

        Terminal terminal = await chat.RunAsync();

        Assert.Single(chat.Messages);

        Assert.Contains("could not deliver", terminal.Transcript);
    }

    [Fact]
    public async Task Escape_dismisses_help_and_quit_before_stopping_and_quit_is_deliberate()
    {
        ActiveChat chat = new();

        chat.Event(Token("partial"));

        chat.On("Arcanum › partial", () => chat.Type("keep\eOP"));

        chat.On("Esc closes help", () => chat.Type("\e"));

        chat.When(t => t.CaretRow == "You › keep" && !t.Transcript.Contains("Esc closes help", StringComparison.Ordinal),
            () => chat.Type("\x11"));

        chat.On("Enter quit", () => chat.Type("\e"));

        chat.When(t => t.CaretRow == "You › keep" && !t.Transcript.Contains("Enter quit", StringComparison.Ordinal),
            () => chat.Type("\x11"));

        chat.On("Enter quit", () => chat.Type("\r"));

        Terminal terminal = await chat.RunAsync(quit: false);

        Assert.Empty(chat.Controls);

        Assert.Contains("detached", terminal.Transcript);
    }

    [Fact]
    public async Task Ctrl_C_stops_a_human_question_and_repeated_stop_detaches_without_crossing_turns()
    {
        ActiveChat chat = new();

        chat.OnControl = async path =>
        {
            await chat.Release.Task;

            return chat.Status("stopped");
        };

        chat.Event(new(IntelligenceEventType.ToolCall, "ask_human", ToolCall: new("human", "ask_human",
            """{"question":"Proceed?","promptId":"p1"}""")));

        chat.On("Enter answer", () => chat.Type("not sent\x03"));

        chat.When(t => chat.Controls.Count == 1 && t.Transcript.Contains("Stop", StringComparison.Ordinal),
            () => chat.Type("\x03"));

        chat.When(t => !t.Busy && t.Transcript.Contains("detached", StringComparison.Ordinal),
            () => chat.Type("second\r"));

        chat.On("Arcanum › two", () => chat.Release.TrySetResult());

        Terminal terminal = await chat.RunAsync(nextPrompt: "second");

        Assert.Empty(chat.Answers);

        Assert.Equal("POST " + chat.WorkPath + "/stop", Assert.Single(chat.Controls));

        Assert.DoesNotContain("Work stopped", terminal.Transcript);

        Assert.DoesNotContain("[cancelled]", terminal.Transcript);

        Assert.DoesNotContain("not sent", terminal.Transcript);
    }

    [Fact]
    public async Task Disconnected_stream_waits_for_exact_work_to_settle_before_returning_to_idle()
    {
        ActiveChat chat = new();

        chat.OnControl = async path =>
        {
            await chat.Release.Task;

            return chat.Status("interrupted");
        };

        chat.Event(Token("partial"));

        chat.On("Arcanum › partial", chat.Disconnect);

        chat.When(t => chat.Controls.Count == 1 && t.Transcript.Contains("Waiting for host settlement", StringComparison.Ordinal),
            () => chat.Type("retain\r"));

        chat.When(t => t.CaretRow == "You › retain", () => chat.Release.TrySetResult());

        chat.When(t => !t.Busy && t.CaretRow == "You › retain", () => chat.Type("\x15"));

        Terminal terminal = await chat.RunAsync();

        Assert.Equal("GET " + chat.WorkPath, Assert.Single(chat.Controls));

        Assert.Contains("Work was interrupted", terminal.Transcript);
    }

    [Fact]
    public async Task Missing_or_foreign_work_status_never_releases_the_session_gate()
    {
        ActiveChat chat = new();

        chat.OnControl = path => Task.FromResult(chat.Controls.Count switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            2 => ActiveChat.Json($$"""{"isSuccess":true,"data":{"workId":"{{Guid.NewGuid()}}","state":"stopped"} }"""),
            _ => chat.Status("completed"),
        });

        chat.Event(Token("partial"));

        chat.On("Arcanum › partial", chat.Disconnect);

        chat.On("unconfirmed", () => chat.Type("late\r"));

        chat.When(t => !t.Busy && t.CaretRow == "You › late", () => chat.Type("\x15"));

        Terminal terminal = await chat.RunAsync();

        Assert.Equal(3, chat.Controls.Count);

        Assert.All(chat.Controls, call => Assert.Equal("GET " + chat.WorkPath, call));

        Assert.DoesNotContain("Work stopped", terminal.Transcript);
    }

    [Fact]
    public async Task Steering_survives_an_edit_back_to_the_original_text_and_an_out_of_order_receipt()
    {
        ActiveChat chat = new();

        chat.OnMessage = async input =>
        {
            if (chat.Messages.Count == 1)
            {
                await chat.Release.Task;
            }

            return chat.Receipt(input.MessageId, "consumed");
        };

        chat.Event(Token("working"));

        chat.On("Arcanum › working", () => chat.Type("same\r"));

        chat.When(_ => chat.Messages.Count == 1, () => chat.Type("!\b"));

        chat.When(t => t.CaretRow == "You › same", () => chat.Release.TrySetResult());

        chat.When(t => t.Transcript.Contains("Message accepted", StringComparison.Ordinal) && t.CaretRow == "You › same",
            () => chat.Type("\u0015second\r"));

        chat.When(t => chat.Messages.Count == 2 && t.CaretRow == "You › ", () =>
        {
            chat.Event(new IntelligenceEvent(IntelligenceEventType.WorkContinuation, "late", "foreign")
            {
                WorkMessage = new(Guid.NewGuid(), Guid.NewGuid(), 1, "consumed", AttemptId: Guid.NewGuid()),
            });

            chat.Finish();
        });

        Terminal terminal = await chat.RunAsync();

        Assert.DoesNotContain("foreign", terminal.Transcript);

        Assert.Equal(["same", "second"], chat.Messages.Select(m =>
            JsonSerializer.Deserialize(m, ArcanumJsonContext.Default.InferenceWorkMessageRequest)!.Input.Prompt));
    }

    [Fact]
    public async Task Idle_shortcut_help_never_advertises_steering_and_ctrl_c_clears_in_place()
    {
        using HostApi api = new();

        Queue<ConsoleKeyInfo> keys = new("unsent\eOP".Select(Key));

        int phase = 0;

        string? help = null;

        Terminal terminal = new(12, "")
        {
            ResizeOnLaunch = 48,
            Next = keys.Dequeue,
            Available = t =>
            {
                if (keys.Count > 0)
                {
                    return true;
                }

                if (phase == 0 && t.Transcript.Contains("Esc closes help", StringComparison.Ordinal))
                {
                    help = t.Transcript;

                    keys.Enqueue(Key('\e'));

                    phase++;
                }
                else if (phase == 1 && t.CaretRow == "You › unsent" && !t.Transcript.Contains("Esc closes help", StringComparison.Ordinal))
                {
                    keys.Enqueue(Key('\x03'));

                    phase++;
                }
                else if (phase == 2 && t.CaretRow == "You › ")
                {
                    keys.Enqueue(Key('\x11'));

                    phase++;
                }

                return keys.Count > 0;
            },
        };

        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(5));

        Assert.Equal(0, await LaunchAsync(api, terminal, cancellationToken: stop.Token));

        Assert.NotNull(help);

        Assert.DoesNotContain("Enter steer", help);

        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Enter_during_session_refresh_does_not_become_the_next_turn()
    {
        Guid session = Guid.NewGuid();

        ActiveChat chat = new() { BindSession = session };

        chat.Event(new(IntelligenceEventType.SessionBound, "bound", session.ToString("D")));

        chat.Event(Token("finishing"));

        chat.On("Arcanum › finishing", chat.Finish);

        chat.When(_ => chat.Reconciling.Task.IsCompleted, () => chat.Type("too late\r"));

        chat.When(t => t.CaretRow == "You › too late", () => chat.Release.TrySetResult());

        chat.When(t => !t.Busy && t.CaretRow == "You › too late", () => chat.Type("\x15"));

        await chat.RunAsync();

        Assert.Empty(chat.Controls);
    }

    [Fact]
    public async Task A_foreign_session_continuation_cannot_interrupt_the_active_answer()
    {
        Guid session = Guid.NewGuid();

        ActiveChat chat = new() { BindSession = session };

        chat.Event(new(IntelligenceEventType.SessionBound, "bound", session.ToString("D")));

        chat.Event(Token("before"));

        chat.On("Arcanum › before", () =>
        {
            chat.Event(new IntelligenceEvent(IntelligenceEventType.WorkContinuation, "late", "foreign")
            {
                WorkMessage = new(chat.WorkId, Guid.NewGuid(), 2, "consumed", Guid.NewGuid(), AttemptId: Guid.NewGuid()),
            });

            chat.Event(Token(" after"));

            chat.Release.TrySetResult();

            chat.Finish();
        });

        Terminal terminal = await chat.RunAsync();

        Assert.Contains("Arcanum › before after", terminal.Transcript);

        Assert.DoesNotContain("foreign", terminal.Transcript);
    }
}
