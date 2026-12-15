using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Tests.Fixtures;

namespace RetroDownfall.Arcanum.Tests.Api;

[Collection("ApiHost")]
public sealed class InferenceWorkSteeringTests
{
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Correction_interrupts_provider_then_continues_same_work_and_session(bool keyed)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        SteeringChat chat = new();

        await using ArcanumWebApplicationFactory factory = new()
        {
            ServiceOverrides = services =>
            {
                services.RemoveAll<IArcanumIntelligenceProvider>();

                services.AddScoped<IArcanumIntelligenceProvider>(sp => sp.GetRequiredService<WizardIntelligenceProvider>());

                services.RemoveAll<IChatClientFactory>();

                services.AddSingleton<IChatClientFactory>(sp =>
                    new SteeringChatFactory(chat, sp.GetRequiredService<IOptions<ArcanumSettings>>().Value.Providers[0]));
            },
        };

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient editor = factory.CreateAuthenticatedClient();

        using CancellationTokenSource testDeadline = new(TimeSpan.FromSeconds(35));

        CancellationToken token = testDeadline.Token;

        using HttpRequestMessage request = new(HttpMethod.Post, "/api/intelligence/ping-stream")
        {
            Content = JsonContent.Create(new PingRequest("Implement the original goal.", SkipSpellRouting: true, DisableAllTools: true),
                ArcanumJsonContext.Default.PingRequest),
        };

        if (keyed) request.Headers.Add("Idempotency-Key", "live-steering-original");

        try
        {
            using HttpResponseMessage active = await sender.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

            Assert.Equal(HttpStatusCode.OK, active.StatusCode);

            Guid workId = Guid.Parse(Assert.Single(active.Headers.GetValues("X-Arcanum-Work-Id")));

            await chat.FirstCall.WaitAsync(token);

            Guid messageId = Guid.NewGuid();

            string messageUrl = $"/api/intelligence/work/{workId:D}/messages";

            string json = $$"""{"messageId":"{{messageId:D}}","input":{"prompt":"Use the corrected requirement."} }""";

            using HttpResponseMessage admitted = await editor.PostAsync(messageUrl, new StringContent(json, Encoding.UTF8, "application/json"), token);

            Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);

            await chat.FirstInterrupted.WaitAsync(token);

            Assert.False(chat.Continuation.IsCompleted);

            using HttpResponseMessage retry = await editor.PostAsync(messageUrl, new StringContent(json, Encoding.UTF8, "application/json"), token);

            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);

            chat.AllowSettlement();

            string[] continuation = await chat.Continuation.WaitAsync(token);

            Assert.Contains("Implement the original goal.", continuation);

            Assert.Equal(1, continuation.Count(text => text == "Use the corrected requirement."));

            string events = await active.Content.ReadAsStringAsync(token);

            Assert.Contains("\"type\":\"workContinuation\"", events, StringComparison.Ordinal);

            Assert.Contains("Corrected answer.", events, StringComparison.Ordinal);

            Assert.DoesNotContain("Hub.InferenceStopped", events, StringComparison.Ordinal);

            using HttpResponseMessage receipt = await editor.GetAsync($"{messageUrl}/{messageId:D}", token);

            Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);

            using JsonDocument response = JsonDocument.Parse(await receipt.Content.ReadAsStringAsync(token));

            JsonElement data = response.RootElement.GetProperty("data");

            Assert.Equal(workId, data.GetProperty("workId").GetGuid());

            Assert.Equal("consumed", data.GetProperty("state").GetString());

            Assert.NotEqual(Guid.Empty, data.GetProperty("sessionId").GetGuid());

            Assert.NotEqual(Guid.Empty, data.GetProperty("userEntryId").GetGuid());

            using HttpResponseMessage lateRetry = await editor.PostAsync(messageUrl, new StringContent(json, Encoding.UTF8, "application/json"), token);

            Assert.Equal(HttpStatusCode.OK, lateRetry.StatusCode);

            using HttpResponseMessage changedRetry = await editor.PostAsync(messageUrl,
                new StringContent(json.Replace("corrected requirement", "unrelated task", StringComparison.Ordinal), Encoding.UTF8, "application/json"), token);

            Assert.Equal(HttpStatusCode.Conflict, changedRetry.StatusCode);

            if (keyed)
            {
                using HttpRequestMessage originalRetry = new(HttpMethod.Post, "/api/intelligence/ping-stream")
                {
                    Content = JsonContent.Create(new PingRequest("Implement the original goal.", SkipSpellRouting: true, DisableAllTools: true),
                        ArcanumJsonContext.Default.PingRequest),
                };

                originalRetry.Headers.Add("Idempotency-Key", "live-steering-original");

                using HttpResponseMessage result = await sender.SendAsync(originalRetry, token);

                Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);

                Assert.Contains("Hub.InferenceWorkSteered", await result.Content.ReadAsStringAsync(token), StringComparison.Ordinal);
            }

            Assert.Equal(2, chat.DispatchCount);
        }
        finally
        {
            chat.AllowSettlement();
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_while_steering_unwinds_holds_the_correction_without_dispatching_again(bool keyed)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        SteeringChat chat = new();

        await using ArcanumWebApplicationFactory factory = new()
        {
            ServiceOverrides = services =>
            {
                services.RemoveAll<IArcanumIntelligenceProvider>();
                services.AddScoped<IArcanumIntelligenceProvider>(sp => sp.GetRequiredService<WizardIntelligenceProvider>());
                services.RemoveAll<IChatClientFactory>();
                services.AddSingleton<IChatClientFactory>(sp =>
                    new SteeringChatFactory(chat, sp.GetRequiredService<IOptions<ArcanumSettings>>().Value.Providers[0]));
            },
        };

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient operatorClient = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));

        CancellationToken token = deadline.Token;

        using HttpRequestMessage request = new(HttpMethod.Post, "/api/intelligence/ping-stream")
        {
            Content = JsonContent.Create(new PingRequest("Run the original task.", SkipSpellRouting: true, DisableAllTools: true),
                ArcanumJsonContext.Default.PingRequest),
        };

        if (keyed)
        {
            request.Headers.Add("Idempotency-Key", "stop-during-steer");
        }

        try
        {
            using HttpResponseMessage stream = await sender.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

            Assert.Equal(HttpStatusCode.OK, stream.StatusCode);

            Guid work = Guid.Parse(Assert.Single(stream.Headers.GetValues("X-Arcanum-Work-Id")));

            await chat.FirstCall.WaitAsync(token);

            var message = new RetroDownfall.Arcanum.Core.Intelligence.Models.InferenceWorkMessageRequest(
                Guid.NewGuid(), new PingRequest("Keep this correction for later."));

            string messageUrl = $"/api/intelligence/work/{work:D}/messages";

            using HttpResponseMessage queued = await operatorClient.PostAsync(messageUrl,
                JsonContent.Create(message, ArcanumJsonContext.Default.InferenceWorkMessageRequest), token);

            Assert.Equal(HttpStatusCode.OK, queued.StatusCode);

            await chat.FirstInterrupted.WaitAsync(token);

            Assert.False(chat.Continuation.IsCompleted);

            InferenceWorkRegistry registry = factory.Services.GetRequiredService<InferenceWorkRegistry>();

            using (await registry.Find(work)!.EnterMessageOrderAsync(token))
            {
                using HttpResponseMessage stopped = await operatorClient.PostAsync($"/api/intelligence/work/{work:D}/stop",
                    content: null, token).WaitAsync(TimeSpan.FromSeconds(5), token);

                Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);

                using JsonDocument status = JsonDocument.Parse(await stopped.Content.ReadAsStringAsync(token));

                Assert.Equal("stopRequested", status.RootElement.GetProperty("data").GetProperty("state").GetString());
            }

            Assert.Equal(1, chat.DispatchCount);

            chat.AllowSettlement();

            string events = await stream.Content.ReadAsStringAsync(token);

            Assert.Contains("Hub.InferenceStopped", events, StringComparison.Ordinal);

            Assert.DoesNotContain("\"type\":\"workContinuation\"", events, StringComparison.Ordinal);

            using HttpResponseMessage retried = await operatorClient.PostAsync(messageUrl,
                JsonContent.Create(message, ArcanumJsonContext.Default.InferenceWorkMessageRequest), token);

            Assert.Equal(HttpStatusCode.OK, retried.StatusCode);

            using JsonDocument receipt = JsonDocument.Parse(await retried.Content.ReadAsStringAsync(token));

            Assert.Equal("held", receipt.RootElement.GetProperty("data").GetProperty("state").GetString());

            Assert.Equal(1, chat.DispatchCount);
        }
        finally
        {
            chat.AllowSettlement();
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_after_reply_commit_reports_the_saved_reply_and_holds_the_pending_correction(bool keyed)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        const string savedReply = "The original answer was saved.";
        const string correction = "Apply a correction to the saved answer.";
        const string stopMessage = "Reply saved; correction held.";

        SteeringChat chat = new() { FirstAnswer = savedReply };

        TaskCompletionSource replyFinalized = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using ArcanumWebApplicationFactory factory = CreateHeldReplyFactory(chat, replyFinalized, finish.Task);

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient operatorClient = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));

        CancellationToken token = deadline.Token;

        HttpRequestMessage NewRequest()
        {
            HttpRequestMessage request = new(HttpMethod.Post, "/api/intelligence/ping-stream")
            {
                Content = JsonContent.Create(new PingRequest("Run the original task.", SkipSpellRouting: true, DisableAllTools: true),
                    ArcanumJsonContext.Default.PingRequest),
            };

            if (keyed) request.Headers.Add("Idempotency-Key", "stop-with-reply-saved");

            return request;
        }

        try
        {
            using HttpRequestMessage request = NewRequest();

            using HttpResponseMessage active = await sender.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

            Assert.Equal(HttpStatusCode.OK, active.StatusCode);

            Guid workId = Guid.Parse(Assert.Single(active.Headers.GetValues("X-Arcanum-Work-Id")));

            string workUrl = $"/api/intelligence/work/{workId:D}";

            await replyFinalized.Task.WaitAsync(token);

            var running = await operatorClient.GetFromJsonAsync(workUrl, ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto, token);

            Guid sessionId = Assert.IsType<Guid>(running?.Data?.SessionId);

            string entriesUrl = $"/api/sessions/{sessionId:D}/entries";

            var beforeStop = await operatorClient.GetFromJsonAsync(entriesUrl, ArcanumJsonContext.Default.ApiResponseEntryDtoArray, token);

            Assert.Contains(Assert.IsType<EntryDto[]>(beforeStop?.Data), entry => entry.Content == savedReply);

            InferenceWorkMessageRequest message = new(Guid.NewGuid(), new PingRequest(correction));

            using HttpResponseMessage queued = await operatorClient.PostAsync($"{workUrl}/messages",
                JsonContent.Create(message, ArcanumJsonContext.Default.InferenceWorkMessageRequest), token);

            Assert.Equal(HttpStatusCode.OK, queued.StatusCode);

            var pending = await queued.Content.ReadFromJsonAsync(ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageReceiptDto, token);

            Assert.Equal(InferenceWorkMessageStates.Pending, pending?.Data?.State);

            using HttpResponseMessage stopped = await operatorClient.PostAsync($"{workUrl}/stop", null, token);

            Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);

            var acknowledged = await stopped.Content.ReadFromJsonAsync(ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto, token);

            Assert.Equal("stopRequested", acknowledged?.Data?.State);

            finish.TrySetResult();

            string events = await active.Content.ReadAsStringAsync(token);

            Assert.Contains("Hub.InferenceStopped", events, StringComparison.Ordinal);

            Assert.Contains(stopMessage, events, StringComparison.Ordinal);

            Assert.DoesNotContain("\"type\":\"workContinuation\"", events, StringComparison.Ordinal);

            JsonElement settled;

            while (true)
            {
                using HttpResponseMessage status = await operatorClient.GetAsync(workUrl, token);

                Assert.Equal(HttpStatusCode.OK, status.StatusCode);

                using JsonDocument body = JsonDocument.Parse(await status.Content.ReadAsStringAsync(token));

                JsonElement data = body.RootElement.GetProperty("data");

                if (data.GetProperty("state").GetString() != "stopRequested")
                {
                    settled = data.Clone();
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25), token);
            }

            Assert.Equal("stopped", settled.GetProperty("state").GetString());

            Assert.Equal(stopMessage, settled.GetProperty("stopDetail").GetString());

            var retained = await operatorClient.GetFromJsonAsync($"{workUrl}/messages/{message.MessageId:D}",
                ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageReceiptDto, token);

            Assert.Equal(InferenceWorkMessageStates.Held, retained?.Data?.State);

            Assert.Null(retained?.Data?.UserEntryId);

            var afterStop = await operatorClient.GetFromJsonAsync(entriesUrl, ArcanumJsonContext.Default.ApiResponseEntryDtoArray, token);

            EntryDto[] entries = Assert.IsType<EntryDto[]>(afterStop?.Data);

            Assert.Single(entries, entry => entry.Content == savedReply);

            Assert.DoesNotContain(entries, entry => entry.Content == correction);

            if (keyed)
            {
                using HttpRequestMessage retry = NewRequest();

                using HttpResponseMessage replay = await sender.SendAsync(retry, token);

                Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);

                string receipt = await replay.Content.ReadAsStringAsync(token);

                Assert.Contains("Hub.InferenceStopped", receipt, StringComparison.Ordinal);

                Assert.Contains(stopMessage, receipt, StringComparison.Ordinal);

                Assert.DoesNotContain(savedReply, receipt, StringComparison.Ordinal);

                Assert.DoesNotContain(correction, receipt, StringComparison.Ordinal);
            }

            Assert.Equal(1, chat.DispatchCount);
        }
        finally
        {
            finish.TrySetResult();
        }
    }

    [SkippableFact]
    public async Task Stop_after_reply_commit_with_no_pending_input_reports_natural_completion()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        const string reply = "The task is complete.";

        SteeringChat chat = new() { FirstAnswer = reply };

        TaskCompletionSource replyFinalized = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using ArcanumWebApplicationFactory factory = CreateHeldReplyFactory(chat, replyFinalized, finish.Task);

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient operatorClient = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));

        CancellationToken token = deadline.Token;

        static HttpRequestMessage NewRequest()
        {
            HttpRequestMessage request = new(HttpMethod.Post, "/api/intelligence/ping-stream")
            {
                Content = JsonContent.Create(new PingRequest("Run the original task.", SkipSpellRouting: true, DisableAllTools: true),
                    ArcanumJsonContext.Default.PingRequest),
            };

            request.Headers.Add("Idempotency-Key", "late-stop-no-pending-input");

            return request;
        }

        try
        {
            using HttpRequestMessage request = NewRequest();

            using HttpResponseMessage active = await sender.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

            Assert.Equal(HttpStatusCode.OK, active.StatusCode);

            Guid workId = Guid.Parse(Assert.Single(active.Headers.GetValues("X-Arcanum-Work-Id")));

            string stopUrl = $"/api/intelligence/work/{workId:D}/stop";

            await replyFinalized.Task.WaitAsync(token);

            using HttpResponseMessage lateStop = await operatorClient.PostAsync(stopUrl, null, token);

            Assert.Equal(HttpStatusCode.OK, lateStop.StatusCode);

            var status = await lateStop.Content.ReadFromJsonAsync(ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto, token);

            Assert.Contains(status?.Data?.State, new[] { "settling", "completed" });

            finish.TrySetResult();

            string events = await active.Content.ReadAsStringAsync(token);

            Assert.Contains(reply, events, StringComparison.Ordinal);

            Assert.Contains("\"type\":\"result\"", events, StringComparison.Ordinal);

            Assert.DoesNotContain("Hub.InferenceStopped", events, StringComparison.Ordinal);

            using HttpRequestMessage retry = NewRequest();

            using HttpResponseMessage replay = await sender.SendAsync(retry, token);

            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);

            Assert.Equal(events, await replay.Content.ReadAsStringAsync(token));

            using HttpResponseMessage repeatedStop = await operatorClient.PostAsync(stopUrl, null, token);

            Assert.Equal(HttpStatusCode.OK, repeatedStop.StatusCode);

            var outcome = await repeatedStop.Content.ReadFromJsonAsync(ArcanumJsonContext.Default.ApiResponseInferenceWorkStatusDto, token);

            Assert.Equal("completed", outcome?.Data?.State);

            Assert.Equal(1, chat.DispatchCount);
        }
        finally
        {
            finish.TrySetResult();
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_during_selected_correction_preparation_holds_the_input_despite_a_late_refusal(bool keyed)
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        SteeringChat chat = new();

        Guid attachmentId = Guid.NewGuid();

        ConcurrentDictionary<Guid, SessionAttachmentRecord> attachments = new();

        TaskCompletionSource<CancellationToken> selected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource allowRefusal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource callbackStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TaskCompletionSource releaseCallback = new(TaskCreationOptions.RunContinuationsAsynchronously);

        int validations = 0;

        await using ArcanumWebApplicationFactory factory = new()
        {
            SettingsOverride = settings =>
            {
                settings.Features.Attachments = true;

                return settings;
            },
            ServiceOverrides = services =>
            {
                services.RemoveAll<IArcanumIntelligenceProvider>();
                services.AddScoped<IArcanumIntelligenceProvider>(sp => sp.GetRequiredService<WizardIntelligenceProvider>());
                services.RemoveAll<IChatClientFactory>();
                services.AddSingleton<IChatClientFactory>(sp =>
                    new SteeringChatFactory(chat, sp.GetRequiredService<IOptions<ArcanumSettings>>().Value.Providers[0]));
                services.RemoveAll<ISessionAttachmentStore>();
                services.AddSingleton<ISessionAttachmentStore>(new NoOpSessionAttachmentStore(
                    records: attachments,
                    validateReferences: async ct =>
                    {
                        if (Interlocked.Increment(ref validations) == 1) return;

                        selected.TrySetResult(ct);

                        await allowRefusal.Task;

                        throw new SessionAttachmentReferenceException(attachmentId, SessionAttachmentReferenceFailure.NotFound);
                    }));
            },
        };

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient operatorClient = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));

        CancellationToken token = deadline.Token;

        using HttpResponseMessage created = await operatorClient.PostAsync("/api/sessions",
            JsonContent.Create(new CreateSessionRequest(null, "Stop during correction preparation"),
                ArcanumJsonContext.Default.CreateSessionRequest), token);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var session = await created.Content.ReadFromJsonAsync(ArcanumJsonContext.Default.ApiResponseSessionDetailDto, token);

        Guid sessionId = Assert.IsType<SessionDetailDto>(session?.Data).Id;

        attachments[attachmentId] = new(attachmentId, sessionId, null, null, SessionAttachmentState.Bound,
            "context.txt", "context.txt", 1, "context.txt", new string('a', 64), "text/plain", 7,
            SessionAttachmentKind.Text, DateTimeOffset.UtcNow);

        using HttpRequestMessage request = new(HttpMethod.Post, "/api/intelligence/ping-stream")
        {
            Content = JsonContent.Create(
                new PingRequest("Run the original task.", SessionId: sessionId, SkipSpellRouting: true, DisableAllTools: true),
                ArcanumJsonContext.Default.PingRequest),
        };

        if (keyed) request.Headers.Add("Idempotency-Key", "stop-during-correction-preparation");

        CancellationTokenRegistration registration = default;

        try
        {
            using HttpResponseMessage stream = await sender.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

            Assert.Equal(HttpStatusCode.OK, stream.StatusCode);

            Guid workId = Guid.Parse(Assert.Single(stream.Headers.GetValues("X-Arcanum-Work-Id")));

            await chat.FirstCall.WaitAsync(token);

            const string correction = "Keep this correction for later.";

            InferenceWorkMessageRequest message = new(Guid.NewGuid(), new PingRequest(correction, AttachmentReferences: [attachmentId]));

            string workUrl = $"/api/intelligence/work/{workId:D}";

            using HttpResponseMessage queued = await operatorClient.PostAsync($"{workUrl}/messages",
                JsonContent.Create(message, ArcanumJsonContext.Default.InferenceWorkMessageRequest), token);

            Assert.Equal(HttpStatusCode.OK, queued.StatusCode);

            await chat.FirstInterrupted.WaitAsync(token);

            chat.AllowSettlement();

            CancellationToken preparationToken = await selected.Task.WaitAsync(token);

            InferenceWorkRegistry registry = factory.Services.GetRequiredService<InferenceWorkRegistry>();

            registration = registry.Find(workId)!.StopToken.Register(() =>
            {
                callbackStarted.TrySetResult();

                releaseCallback.Task.GetAwaiter().GetResult();
            });

            using HttpResponseMessage stopped = await operatorClient.PostAsync($"{workUrl}/stop", null, token)
                .WaitAsync(TimeSpan.FromSeconds(5), token);

            Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);

            using JsonDocument status = JsonDocument.Parse(await stopped.Content.ReadAsStringAsync(token));

            Assert.Equal("stopRequested", status.RootElement.GetProperty("data").GetProperty("state").GetString());

            await callbackStarted.Task.WaitAsync(token);

            Assert.False(preparationToken.IsCancellationRequested);

            allowRefusal.TrySetResult();

            // The stopped frame follows inbox settlement and is written while the Stop callback runs.
            using StreamReader lines = new(await stream.Content.ReadAsStreamAsync(token));

            bool sawStopped = false;

            while (await lines.ReadLineAsync(token) is { } line)
            {
                Assert.DoesNotContain("\"type\":\"workContinuation\"", line, StringComparison.Ordinal);

                if (!line.Contains("Hub.InferenceStopped", StringComparison.Ordinal)) continue;

                sawStopped = true;
                break;
            }

            Assert.True(sawStopped);

            Assert.False(preparationToken.IsCancellationRequested);

            using HttpResponseMessage fetched = await operatorClient.GetAsync($"{workUrl}/messages/{message.MessageId:D}", token);

            Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);

            var result = await fetched.Content.ReadFromJsonAsync(ArcanumJsonContext.Default.ApiResponseInferenceWorkMessageReceiptDto, token);

            InferenceWorkMessageReceiptDto receipt = Assert.IsType<InferenceWorkMessageReceiptDto>(result?.Data);

            Assert.Equal(InferenceWorkMessageStates.Held, receipt.State);

            Assert.Null(receipt.UserEntryId);

            Assert.Equal(1, chat.DispatchCount);

            using HttpResponseMessage entries = await operatorClient.GetAsync($"/api/sessions/{sessionId:D}/entries", token);

            Assert.Equal(HttpStatusCode.OK, entries.StatusCode);

            var history = await entries.Content.ReadFromJsonAsync(ArcanumJsonContext.Default.ApiResponseEntryDtoArray, token);

            Assert.DoesNotContain(Assert.IsType<EntryDto[]>(history?.Data), entry => entry.Content == correction);
        }
        finally
        {
            releaseCallback.TrySetResult();

            registration.Dispose();

            allowRefusal.TrySetResult();

            chat.AllowSettlement();
        }
    }

    [SkippableFact]
    public async Task Rapid_corrections_preserve_the_first_corrections_explicit_attachment_in_a_provider_request()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        const string attachedText = "explicit context from the first queued correction";

        SteeringChat chat = new();

        await using ArcanumWebApplicationFactory factory = new()
        {
            ServiceOverrides = services =>
            {
                services.RemoveAll<IArcanumIntelligenceProvider>();
                services.AddScoped<IArcanumIntelligenceProvider>(sp => sp.GetRequiredService<WizardIntelligenceProvider>());
                services.RemoveAll<IChatClientFactory>();
                services.AddSingleton<IChatClientFactory>(sp =>
                    new SteeringChatFactory(chat, sp.GetRequiredService<IOptions<ArcanumSettings>>().Value.Providers[0]));
            },
        };

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient operatorClient = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));

        CancellationToken token = deadline.Token;

        try
        {
            using HttpRequestMessage request = new(HttpMethod.Post, "/api/intelligence/ping-stream")
            {
                Content = JsonContent.Create(new PingRequest("Start the original task.", SkipSpellRouting: true, DisableAllTools: true),
                    ArcanumJsonContext.Default.PingRequest),
            };

            using HttpResponseMessage stream = await sender.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

            Assert.Equal(HttpStatusCode.OK, stream.StatusCode);

            Guid work = Guid.Parse(Assert.Single(stream.Headers.GetValues("X-Arcanum-Work-Id")));

            string url = $"/api/intelligence/work/{work:D}/messages";

            await chat.FirstCall.WaitAsync(token);

            var first = new RetroDownfall.Arcanum.Core.Intelligence.Models.InferenceWorkMessageRequest(Guid.NewGuid(),
                new PingRequest("First correction.", AttachedFiles: [new("first-correction.txt", attachedText)]));

            using HttpResponseMessage firstAccepted = await operatorClient.PostAsync(url,
                JsonContent.Create(first, ArcanumJsonContext.Default.InferenceWorkMessageRequest), token);

            Assert.Equal(HttpStatusCode.OK, firstAccepted.StatusCode);

            await chat.FirstInterrupted.WaitAsync(token);

            var second = new RetroDownfall.Arcanum.Core.Intelligence.Models.InferenceWorkMessageRequest(
                Guid.NewGuid(), new PingRequest("Second correction."));

            using HttpResponseMessage secondAccepted = await operatorClient.PostAsync(url,
                JsonContent.Create(second, ArcanumJsonContext.Default.InferenceWorkMessageRequest), token);

            Assert.Equal(HttpStatusCode.OK, secondAccepted.StatusCode);

            chat.AllowSettlement();

            _ = await stream.Content.ReadAsStringAsync(token);

            Assert.Contains(chat.ObservedContinuationText, text => text.Contains(attachedText, StringComparison.Ordinal));

            using HttpResponseMessage list = await operatorClient.GetAsync(url, token);

            Assert.Equal(HttpStatusCode.OK, list.StatusCode);

            using JsonDocument receipts = JsonDocument.Parse(await list.Content.ReadAsStringAsync(token));

            JsonElement[] ordered = receipts.RootElement.GetProperty("data").EnumerateArray().ToArray();

            Assert.Equal([first.MessageId, second.MessageId], ordered.Select(item => item.GetProperty("messageId").GetGuid()));

            Assert.All(ordered, item => Assert.Equal("consumed", item.GetProperty("state").GetString()));
        }
        finally
        {
            chat.AllowSettlement();
        }
    }

    [SkippableFact]
    public async Task Correction_retires_a_native_human_prompt_and_does_not_answer_it()
    {
        Skip.IfNot(GrimoireFixture.SqlCipherAvailable, GrimoireFixture.SqlCipherUnavailableReason);

        SteeringChat chat = new() { AskHuman = true };

        await using ArcanumWebApplicationFactory factory = new()
        {
            SettingsOverride = settings =>
            {
                settings.Providers[0].ContextWindowLimit = 65536;

                return settings;
            },
            ServiceOverrides = services =>
            {
                services.RemoveAll<IArcanumIntelligenceProvider>();

                services.AddScoped<IArcanumIntelligenceProvider>(sp => sp.GetRequiredService<WizardIntelligenceProvider>());

                services.RemoveAll<IChatClientFactory>();

                services.AddSingleton<IChatClientFactory>(sp =>
                    new SteeringChatFactory(chat, sp.GetRequiredService<IOptions<ArcanumSettings>>().Value.Providers[0]));
            },
        };

        using HttpClient sender = factory.CreateAuthenticatedClient();

        using HttpClient operatorClient = factory.CreateAuthenticatedClient();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(35));

        CancellationToken token = deadline.Token;

        using HttpRequestMessage request = new(HttpMethod.Post, "/api/intelligence/ping-stream")
        {
            Content = JsonContent.Create(new PingRequest("Work on the original task.", SkipSpellRouting: true),
                ArcanumJsonContext.Default.PingRequest),
        };

        using HttpResponseMessage active = await sender.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

        Assert.Equal(HttpStatusCode.OK, active.StatusCode);

        Guid workId = Guid.Parse(Assert.Single(active.Headers.GetValues("X-Arcanum-Work-Id")));

        await using Stream body = await active.Content.ReadAsStreamAsync(token);

        using StreamReader lines = new(body);

        string? promptId = null;

        List<string> observed = [];

        while (await lines.ReadLineAsync(token) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            observed.Add(line);

            using JsonDocument frame = JsonDocument.Parse(line);

            if (frame.RootElement.GetProperty("type").GetString() != "toolCall") continue;

            JsonElement call = frame.RootElement.GetProperty("toolCall");

            if (call.GetProperty("name").GetString() != "ask_human") continue;

            using JsonDocument arguments = JsonDocument.Parse(call.GetProperty("argumentsJson").GetString()!);

            promptId = arguments.RootElement.GetProperty("promptId").GetString();

            break;
        }

        Assert.False(string.IsNullOrWhiteSpace(promptId), string.Join('\n', observed));

        var message = new RetroDownfall.Arcanum.Core.Intelligence.Models.InferenceWorkMessageRequest(
            Guid.NewGuid(), new PingRequest("Proceed with the corrected task."));

        using HttpResponseMessage accepted = await operatorClient.PostAsync(
            $"/api/intelligence/work/{workId:D}/messages",
            JsonContent.Create(message, ArcanumJsonContext.Default.InferenceWorkMessageRequest), token);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        Assert.Contains("Proceed with the corrected task.", await chat.Continuation.WaitAsync(token));

        string continued = await lines.ReadToEndAsync(token);

        Assert.Contains("Corrected answer.", continued, StringComparison.Ordinal);

        using HttpResponseMessage lateAnswer = await operatorClient.PostAsync("/api/intelligence/human-response",
            JsonContent.Create(new SubmitHumanResponseRequest(promptId!, "Late answer"),
                ArcanumJsonContext.Default.SubmitHumanResponseRequest), token);

        Assert.Equal(HttpStatusCode.NotFound, lateAnswer.StatusCode);

        Assert.Equal(2, chat.DispatchCount);
    }

    private static ArcanumWebApplicationFactory CreateHeldReplyFactory(
        SteeringChat chat, TaskCompletionSource replyFinalized, Task finish) => new()
    {
        ServiceOverrides = services =>
        {
            services.RemoveAll<IArcanumIntelligenceProvider>();
            services.AddScoped<IArcanumIntelligenceProvider>(sp =>
                new HoldResultInference(sp.GetRequiredService<WizardIntelligenceProvider>(), replyFinalized, finish));
            services.RemoveAll<IChatClientFactory>();
            services.AddSingleton<IChatClientFactory>(sp =>
                new SteeringChatFactory(chat, sp.GetRequiredService<IOptions<ArcanumSettings>>().Value.Providers[0]));
        },
    };

    private sealed class HoldResultInference(WizardIntelligenceProvider inner, TaskCompletionSource replyFinalized, Task finish)
        : IArcanumIntelligenceProvider
    {
        public Task<Result<PromptTurnResult>> ExecutePromptAsync(
            PingRequest request, ArcanumInvocationContext invocationContext, CancellationToken cancellationToken,
            InferenceAuditContext? auditContext = null) =>
            inner.ExecutePromptAsync(request, invocationContext, cancellationToken, auditContext);

        public async IAsyncEnumerable<IntelligenceEvent> StreamPromptAsync(
            PingRequest request, ArcanumInvocationContext invocationContext,
            [EnumeratorCancellation] CancellationToken cancellationToken, InferenceAuditContext? auditContext = null)
        {
            await foreach (IntelligenceEvent frame in inner.StreamPromptAsync(request, invocationContext, cancellationToken, auditContext))
            {
                if (frame.Type == IntelligenceEventType.Result)
                {
                    replyFinalized.TrySetResult();

                    await finish;
                }

                yield return frame;
            }
        }
    }

    private sealed class SteeringChatFactory(SteeringChat chat, ProviderSettings provider) : IChatClientFactory
    {
        public Task<ChatClientLease> ResolveClientAsync(string? targetModel, CancellationToken cancellationToken) =>
            Task.FromResult(new ChatClientLease(chat, provider, provider.Models[0].Name, ownedHttpClient: null));

        public Task<ChatClientLease> ResolveClientAsync(ProviderSettings resolvedProvider, string resolvedModel, CancellationToken cancellationToken) =>
            ResolveClientAsync(resolvedModel, cancellationToken);
    }

    private sealed class SteeringChat : IChatClient
    {
        private readonly TaskCompletionSource _firstCall = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _firstInterrupted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<string[]> _continuation = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _observedContinuationText = new();

        private int _calls;

        internal IEnumerable<string> ObservedContinuationText => _observedContinuationText;

        internal bool AskHuman { get; init; }

        internal string? FirstAnswer { get; init; }

        internal Task FirstCall => _firstCall.Task;

        internal Task FirstInterrupted => _firstInterrupted.Task;

        internal Task<string[]> Continuation => _continuation.Task;

        internal int DispatchCount => Volatile.Read(ref _calls);

        internal void AllowSettlement() => _settlement.TrySetResult();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                if (AskHuman)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant,
                        [new FunctionCallContent("original-question", "ask_human", new Dictionary<string, object?>
                        {
                            ["question"] = "Which direction should the original task take?",
                        })])
                    {
                        FinishReason = ChatFinishReason.ToolCalls,
                    };

                    yield break;
                }

                if (FirstAnswer is { } answer)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, answer) { FinishReason = ChatFinishReason.Stop };

                    yield break;
                }

                try
                {
                    _firstCall.TrySetResult();

                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    if (cancellationToken.IsCancellationRequested) _firstInterrupted.TrySetResult();

                    await _settlement.Task;
                }

                yield break;
            }

            ChatMessage[] continuationMessages = messages.ToArray();

            foreach (ChatMessage message in continuationMessages)
            {
                _observedContinuationText.Enqueue(message.Text);
            }

            _continuation.TrySetResult(continuationMessages.Where(message => message.Role == ChatRole.User).Select(message => message.Text).ToArray());

            yield return new ChatResponseUpdate(ChatRole.Assistant, "Corrected answer.") { FinishReason = ChatFinishReason.Stop };
        }
    }
}
