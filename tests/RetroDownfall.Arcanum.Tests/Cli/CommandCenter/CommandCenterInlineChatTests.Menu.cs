using System.Net;
using System.Text;
using System.Text.Json;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Tower;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed partial class CommandCenterInlineChatTests
{
    private static HttpResponseMessage MenuResult(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($$"""{"isSuccess":true,"data":{{json}} }""", Encoding.UTF8, "application/json"),
    };

    private static async Task<Terminal> MenuAsync(HostApi api, string keys, bool resume = false, int width = 80)
    {
        Terminal terminal = new(12, keys + "\u0011") { ResizeOnLaunch = width };

        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));

        Assert.Equal(0, await LaunchAsync(api, terminal, resume: resume, cancellationToken: limit.Token));

        return terminal;
    }

    [Fact]
    public async Task Menu_slash_opens_after_two_turns_then_dismisses_without_residue_or_lost_history()
    {
        using HostApi api = new();

        Terminal terminal = await MenuAsync(api, "first\nsecond\n/\e");

        string raw = terminal.Output.ToString();

        Assert.Contains("/help", raw);

        Assert.Contains("/keys", raw);

        Assert.DoesNotContain("/help", terminal.Transcript);

        Assert.DoesNotContain("─", terminal.Transcript);

        Assert.DoesNotContain("\e[?1049", raw);

        Assert.Matches(@"(?s)Arcanum › one.*You › second.*Arcanum › two", terminal.Transcript);

        Assert.Equal(1, terminal.Transcript.Split(Logo).Length - 1);

        Assert.Equal(["first", "second"], api.Requests.Select(r => r.Prompt));
    }

    [Theory]
    [InlineData("\u000b")]
    [InlineData("\e[Z")]
    [InlineData("\u000f")]
    public async Task Menu_dismissal_restores_multiline_draft_and_caret(string open)
    {
        using HostApi api = new()
        {
            Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.AbsolutePath switch
            {
                "/api/models" => MenuResult("""[{"model":"from-host","providerName":"Other"}]"""),
                "/api/sessions" => MenuResult("""{"summaries":[],"hasMore":false}"""),
                _ => null,
            }),
        };

        Terminal terminal = await MenuAsync(api, $"one\e[13;2utwo\e[D{open}filter\e!\n", width: 45);

        Assert.Equal("one\ntw!o", Assert.Single(api.Requests).Prompt);

        Assert.DoesNotContain("filter", terminal.Transcript);

        Assert.DoesNotContain("─", terminal.Transcript);
    }

    [Fact]
    public async Task Menu_palette_selects_host_model_and_updates_one_idle_status_without_sending_a_command()
    {
        using HostApi api = new()
        {
            Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.AbsolutePath switch
            {
                "/api/models" => MenuResult("""[{"model":"alpha","providerName":"Origin"},{"model":"beta","providerName":"Remote"}]"""),
                _ => null,
            }),
        };

        Terminal terminal = await MenuAsync(api, "draft\u000bchoose\nremote\n!\n");

        PingRequest ping = Assert.Single(api.Requests);

        Assert.Equal("draft!", ping.Prompt);

        Assert.Equal("beta", ping.Model);

        Assert.Contains("Remote · beta", terminal.Output.ToString());

        Assert.DoesNotContain("listed by", terminal.Transcript);
    }

    [Fact]
    public async Task Menu_slash_completion_and_palette_actions_dispatch_locally_and_preserve_invalid_commands()
    {
        using HostApi api = new();

        Terminal terminal = await MenuAsync(api, "/sta\t\n/new\n\u000bcontext\n/keys\n");

        Assert.Contains("You › /status", terminal.Transcript);

        Assert.Contains("was removed", terminal.Transcript);

        Assert.Contains("/context", terminal.Transcript);

        Assert.Contains("Ctrl+E", terminal.Transcript);

        Assert.DoesNotContain("sidebar", terminal.Transcript, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Menu_refresh_preserves_the_highlighted_session_identity_when_the_order_changes()
    {
        Guid first = Guid.NewGuid();

        Guid chosen = Guid.NewGuid();

        int query = 0;

        string a = $$"""{"id":"{{first}}","title":"A","status":"Active"}""";

        string b = $$"""{"id":"{{chosen}}","title":"B","status":"Active"}""";

        using HostApi api = new()
        {
            SessionId = chosen,
            Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.AbsolutePath switch
            {
                "/api/sessions" => MenuResult($$"""{"summaries":[{{(++query <= 2 ? a + "," + b : b + "," + a)}}],"hasMore":false}"""),
                _ => null,
            }),
        };

        Terminal terminal = await MenuAsync(api, "\u000f\e[B\u0012\nfollow up\n");

        Assert.True(query >= 3);

        Assert.Equal(chosen, Assert.Single(api.Requests).SessionId);

        Assert.Contains(chosen.ToString("D"), terminal.Transcript);

        Assert.Equal(1, terminal.Transcript.Split(Logo).Length - 1);

        Assert.Equal(1, terminal.Transcript.Split("Arcanum › saved").Length - 1);

        Assert.DoesNotContain(first.ToString("N")[..8], terminal.Transcript);
    }

    [Fact]
    public async Task Menu_failed_switch_keeps_the_previous_destination_and_draft()
    {
        Guid missing = Guid.NewGuid();

        using HostApi api = new()
        {
            Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.AbsolutePath switch
            {
                "/api/sessions" => MenuResult($$"""{"summaries":[{"id":"{{missing}}","title":"Missing","status":"Active"}],"hasMore":false}"""),
                _ => null,
            }),
        };

        Terminal terminal = await MenuAsync(api, "stay\u000f\n\n!\n", resume: true);

        Assert.Contains("Error ›", terminal.Transcript);

        PingRequest ping = Assert.Single(api.Requests);

        Assert.Equal(api.SessionId, ping.SessionId);

        Assert.Equal("stay!", ping.Prompt);
    }

    [Theory]
    [InlineData("/clear\n")]
    [InlineData("draft\u000e\n")]
    public async Task Menu_fresh_session_drops_old_draft_history_and_staged_file(string reset)
    {
        using HostApi api = new();

        string name = $"inline-{Guid.NewGuid():N}.txt";

        await File.WriteAllTextAsync(name, "previous Session");

        try
        {
            Terminal terminal = await MenuAsync(api, $"/attach {name}\n{reset}\e[Anew question\n", resume: true);

            PingRequest ping = Assert.Single(api.Requests);

            Assert.Null(ping.SessionId);

            Assert.Null(ping.AttachedFiles);

            Assert.Equal("new question", ping.Prompt);

            Assert.Contains("scrollback", terminal.Transcript);

            Assert.Contains("Arcanum › saved", terminal.Transcript);

            Assert.Equal(1, terminal.Transcript.Split(Logo).Length - 1);
        }
        finally
        {
            File.Delete(name);
        }
    }

    [Theory]
    [InlineData("at")]
    [InlineData("alternative")]
    public async Task Menu_older_answer_forks_by_saved_identity_and_regenerates_only_on_the_branch(string mode)
    {
        Guid source = Guid.NewGuid();

        Guid branch = Guid.NewGuid();

        Guid answer = Guid.NewGuid();

        Guid prompt = Guid.NewGuid();

        string name = $"inline-{Guid.NewGuid():N}.txt";

        string original = $"/clear @{name}";

        string branchDetail = $$"""{"id":"{{branch}}","title":"Fork","status":"Active","forkedFromSessionId":"{{source}}"}""";

        ForkSessionRequest? fork = null;

        List<string> pages = [];

        using HostApi api = new()
        {
            SessionId = source,
            Intercept = async (request, token) =>
            {
                string path = request.RequestUri!.AbsolutePath;

                if (path == $"/api/sessions/{source:D}/entries")
                {
                    pages.Add(request.RequestUri.Query);

                    EntryDto entry = new(answer, source, "assistant", "older answer", null, null, DateTimeOffset.UtcNow);

                    EntryDto[] page = pages.Count == 1
                        ? Enumerable.Range(0, 201).Select(i => entry with { Id = Guid.NewGuid(), Content = $"recent {i}." }).ToArray()
                        : [entry, entry with { Id = prompt, Role = "user", Content = original }];

                    return MenuResult(JsonSerializer.Serialize(page, ArcanumJsonContext.Default.EntryDtoArray));
                }

                if (path == $"/api/sessions/{source:D}/fork/preview")
                {
                    return MenuResult("""{"attachmentCount":0,"attachmentBytes":0,"copyFingerprint":"verified"}""");
                }

                if (path == $"/api/sessions/{source:D}/fork")
                {
                    fork = JsonSerializer.Deserialize(await request.Content!.ReadAsStringAsync(token),
                        ArcanumJsonContext.Default.ForkSessionRequest);

                    return MenuResult(branchDetail);
                }

                if (path == $"/api/sessions/{branch:D}")
                {
                    return MenuResult(branchDetail);
                }

                if (path == $"/api/sessions/{branch:D}/entries" || path == $"/api/sessions/{branch:D}/attachments")
                {
                    return MenuResult("[]");
                }

                return null;
            },
        };

        await File.WriteAllTextAsync(name, "must not be read");

        try
        {
            string followUp = mode == "at" ? "continue\n" : "";

            Terminal terminal = await MenuAsync(api, $"\u0001\u0005older answer\n/fork {mode}\n{followUp}", resume: true);

            Assert.Equal(2, pages.Count);

            Assert.Contains("beforeId=", pages[1]);

            Assert.NotNull(fork);

            Assert.Equal(mode == "at" ? answer : (Guid?)null, fork.UpToEntryId);

            Assert.Equal(mode == "alternative" ? prompt : (Guid?)null, fork.BeforeEntryId);

            Assert.Equal("verified", fork.ExpectedCopyFingerprint);

            PingRequest ping = Assert.Single(api.Requests);

            Assert.Equal(branch, ping.SessionId);

            Assert.Equal(mode == "at" ? "continue" : original, ping.Prompt);

            Assert.Null(ping.AttachedFiles);

            Assert.Contains(answer.ToString("D"), terminal.Transcript);

            Assert.Contains(branch.ToString("D"), terminal.Transcript);

            Assert.Equal(1, terminal.Transcript.Split("recent 0.").Length - 1);
        }
        finally
        {
            File.Delete(name);
        }
    }

    [Fact]
    public async Task Menu_telemetry_and_tool_details_are_on_demand_without_echoing_tool_payloads()
    {
        using HostApi api = new()
        {
            Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
                request.RequestUri!.AbsolutePath.EndsWith("/entries", StringComparison.Ordinal)
                    ? MenuResult($$"""[{"id":"{{Guid.NewGuid()}}","sessionId":"{{request.RequestUri.Segments[3].TrimEnd('/')}}","role":"tool","toolName":"read_file","content":"private file body"}]""")
                    : null),
        };

        Terminal terminal = await MenuAsync(api, "draft\u0014\u0007\n!\n", resume: true);

        Assert.Equal("draft!", Assert.Single(api.Requests).Prompt);

        Assert.Contains("Context telemetry", terminal.Transcript);

        Assert.Contains("read_file", terminal.Transcript);

        Assert.DoesNotContain("private file body", terminal.Transcript);
    }

    [Fact]
    public async Task Menu_enter_on_a_visible_session_does_not_wait_for_refresh_or_retarget()
    {
        Guid chosen = Guid.NewGuid();

        int query = 0;

        bool stalled = false;

        TaskCompletionSource opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using HostApi api = new()
        {
            SessionId = chosen,
            Intercept = async (request, token) =>
            {
                if (request.RequestUri!.AbsolutePath == $"/api/sessions/{chosen:D}")
                {
                    opened.TrySetResult();
                }

                if (request.RequestUri.AbsolutePath != "/api/sessions")
                {
                    return null;
                }

                if (++query == 3)
                {
                    await Task.WhenAny(opened.Task, Task.Delay(TimeSpan.FromSeconds(2), token));

                    stalled = !opened.Task.IsCompleted && !token.IsCancellationRequested;

                    return MenuResult("""{"summaries":[],"hasMore":false}""");
                }

                return MenuResult($$"""{"summaries":[{"id":"{{chosen}}","title":"Visible","status":"Active"}],"hasMore":false}""");
            },
        };

        await MenuAsync(api, "\u000f\u0012\nfollow\n");

        Assert.False(stalled);

        Assert.True(opened.Task.IsCompleted);

        Assert.Equal(chosen, Assert.Single(api.Requests).SessionId);
    }

    [Fact]
    public async Task Menu_pasting_a_slash_argument_uses_the_literal_destination_without_selecting_a_previous_match()
    {
        using HostApi api = new();

        Terminal terminal = await MenuAsync(api, $"/res\e[200~ume {api.SessionId:D}\e[201~\nhello\n");

        Assert.Contains($"Session › Session · {api.SessionId:D}", terminal.Transcript);

        Assert.Equal(api.SessionId, Assert.Single(api.Requests).SessionId);
    }

    [Fact]
    public async Task Menu_clear_help_explains_terminal_retention_and_session_boundaries()
    {
        using HostApi api = new();

        Terminal terminal = await MenuAsync(api, "/help\n/keys\n");

        Assert.Contains("You › /help\n\n", terminal.Transcript);

        Assert.Contains("\n\nYou › /keys\n\n", terminal.Transcript);

        Assert.Contains("/clear", terminal.Transcript);

        Assert.Contains("scrollback", terminal.Transcript);

        Assert.DoesNotContain("clear the transcript view", terminal.Transcript);

        Assert.DoesNotContain("pane", terminal.Transcript, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Menu_bracketed_filter_followed_by_enter_selects_only_the_new_match()
    {
        Guid chosen = Guid.NewGuid();

        string sessions = $$"""
            {"summaries":[
              {"id":"{{Guid.NewGuid()}}","title":"Old row","status":"Active"},
              {"id":"{{chosen}}","title":"Guide","status":"Active"}
            ],"hasMore":false}
            """;

        using HostApi api = new()
        {
            SessionId = chosen,
            Intercept = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/api/sessions"
                ? MenuResult(sessions) : null),
        };

        await MenuAsync(api, "\u000f\e[200~Guide\e[201~\nselected\n");

        Assert.Equal(chosen, Assert.Single(api.Requests).SessionId);
    }

    [Fact]
    public async Task Menu_a_retry_in_flight_cannot_cross_a_session_switch()
    {
        ActiveChat chat = new();

        chat.OnMessage = async input =>
        {
            if (chat.Messages.Count == 1)
            {
                throw new HttpRequestException("lost receipt");
            }

            await chat.Release.Task;

            return chat.Receipt(input.MessageId, "held");
        };

        chat.Event(Token("working"));

        chat.On("Arcanum › working", () => chat.Type("keep this\r"));

        chat.On("unconfirmed", chat.Finish);

        chat.When(t => !t.Busy && t.CaretRow == "You › keep this", () => chat.Type("\r"));

        chat.When(_ => chat.Messages.Count == 2, () => chat.Type("\u000e\r"));

        chat.When(_ => true, () => chat.Release.TrySetResult());

        chat.When(t => t.Transcript.Contains("held", StringComparison.Ordinal)
            || t.Transcript.Contains("New Session ›", StringComparison.Ordinal), () => chat.Type("\x15"));

        Terminal terminal = await chat.RunAsync();

        Assert.DoesNotContain("New Session ›", terminal.Transcript);

        Assert.Contains("held", terminal.Transcript);
    }

    [Fact]
    public async Task Menu_shared_model_lists_all_providers_but_has_one_resolved_status()
    {
        using HostApi api = new()
        {
            Intercept = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath == "/api/models"
                ? MenuResult("""[{"model":"fixture-model","providerName":"Local"},{"model":"fixture-model","providerName":"Other"}]""")
                : null),
        };

        Terminal terminal = await MenuAsync(api, "/model\n\n");

        string raw = terminal.Output.ToString();

        Assert.Contains("listed by: Local, Other", raw);

        Assert.DoesNotContain("Local, Other · fixture-model", raw);

        Assert.Contains("Local · fixture-model", raw.Split("listed by: Local, Other")[^1]);

        Assert.Empty(api.Requests);
    }

    [Fact]
    public async Task Menu_resume_then_branch_parent_and_child_keep_the_exact_destination()
    {
        Guid parent = Guid.NewGuid();

        Guid child = Guid.NewGuid();

        using HostApi api = new()
        {
            SessionId = parent,
            Intercept = (request, _) =>
            {
                string path = request.RequestUri!.AbsolutePath;

                if (path == $"/api/sessions/{child:D}")
                {
                    return Task.FromResult<HttpResponseMessage?>(MenuResult(
                        $$"""{"id":"{{child}}","title":"Child","status":"Active","forkedFromSessionId":"{{parent}}"}"""));
                }

                if (path == $"/api/sessions/{child:D}/entries")
                {
                    return Task.FromResult<HttpResponseMessage?>(MenuResult("[]"));
                }

                return Task.FromResult(path == "/api/sessions"
                    ? MenuResult($$"""{"summaries":[{"id":"{{child}}","title":"Child","status":"Active","forkedFromSessionId":"{{parent}}"}],"hasMore":false}""")
                    : null);
            },
        };

        Terminal terminal = await MenuAsync(api, $"/resume {child:D}\n/branch parent\nfirst\n/branch child\nsecond\n");

        Assert.Equal([parent, child], api.Requests.Select(p => p.SessionId));

        Assert.Equal(2, terminal.Transcript.Split($"Session › Child · {child:D}").Length - 1);

        Assert.Contains($"Session › Session · {parent:D}", terminal.Transcript);
    }
}
