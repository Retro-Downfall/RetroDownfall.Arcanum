using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Cli.CommandCenter;
using RetroDownfall.Arcanum.Cli.Infrastructure;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Coordination;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Cli.CommandCenter;

public sealed class CommandCenterInlineChatTests
{
    private const string Logo =
        "▄▀█ █▀█ █▀▀ ▄▀█ █▄ █ █ █ █▀▄▀█\n" +
        "█▀█ █▀▄ █   █▀█ █ ▀█ █ █ █ ▀ █\n" +
        "▀ █ ▀ ▀ ▀▀▀ ▀ █ ▀  ▀ ▀▀▀ ▀   ▀";

    [Theory]
    [InlineData(12, false)]
    [InlineData(24, true)]
    [InlineData(48, true)]
    public async Task Launch_matches_the_art_and_prompt_without_taking_over_the_screen(int rows, bool color)
    {
        using HostApi api = new();

        Terminal terminal = new(rows, "/exit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal, color));

        string output = terminal.Output.ToString();

        string plain = TerminalTextSanitizer.SanitizeBlock(output);

        Assert.StartsWith($"shell\n{Logo}\nAll rights reserved by Retro Downfall, {DateTime.UtcNow.Year}.\n\n", plain);

        Assert.Equal(1, plain.Split(Logo).Length - 1);

        Assert.Contains(Logo, terminal.FirstScreen);

        string rule = new('─', 79);

        Assert.Contains($"\n\n{rule}\nYou › \n{rule}\nLocal · fixture-model", terminal.FirstScreen);

        Assert.EndsWith("/ commands  Ctrl+J newline  Enter send", terminal.FirstScreen);

        Assert.DoesNotContain(rule, terminal.Transcript);

        Assert.DoesNotContain("Enter send", terminal.Transcript);

        Assert.Contains("You › ", plain);

        Assert.Contains("Local · fixture-model", plain);

        Assert.Contains("/ commands", plain);

        Assert.Contains("Enter send", plain);

        Assert.Equal(color, output.Contains("\e[38;2;96;165;250mYou ›", StringComparison.Ordinal));

        Assert.Equal(color, output.Contains("\e[38;2;220;220;225m", StringComparison.Ordinal));

        Assert.DoesNotContain("\e[?", output);

        Assert.DoesNotContain("\e[2J", output);

        Assert.DoesNotContain("\e[3J", output);

        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData(ConsoleColor.White, "38;2;31;41;55", "38;2;71;85;105")]
    [InlineData(ConsoleColor.Gray, "38;2;31;41;55", "38;2;71;85;105")]
    [InlineData(ConsoleColor.Black, "38;2;220;220;225", "38;2;173;177;189")]
    [InlineData(null, "39", "39")]
    public async Task Banner_follows_the_terminal_background_without_painting_over_it(
        ConsoleColor? background, string foreground, string muted)
    {
        using HostApi api = new();

        Terminal terminal = new(12, "/quit\n") { BackgroundColor = background };

        Assert.Equal(0, await LaunchAsync(api, terminal, color: true));

        string output = terminal.Output.ToString();

        foreach (string row in Logo.Split('\n'))
        {
            Assert.Contains($"\e[{foreground}m{row}\e[0m", output);
        }

        Assert.Contains($"\e[{muted}mAll rights reserved by Retro Downfall", output);

        Assert.DoesNotContain("\e[48;", output);

        Assert.DoesNotContain("\e]", output);
    }

    [Fact]
    public async Task Input_ready_at_the_first_prompt_is_echoed_only_once()
    {
        using HostApi api = new();

        Terminal terminal = new(12, "first\n/quit\n") { ImmediateInput = true };

        Assert.Equal(0, await LaunchAsync(api, terminal));

        Assert.Equal(1, terminal.Transcript.Split("first").Length - 1);

        Assert.Equal("first", Assert.Single(api.Requests).Prompt);
    }

    [Fact]
    public async Task Follow_ups_keep_the_first_binding_and_recover_from_a_rejected_prompt()
    {
        using HostApi api = new();

        Terminal terminal = new(24, "  \nfirst\nsecond\nreject\nthird\n/quit\nunexpected\n");

        Assert.Equal(0, await LaunchAsync(api, terminal));

        Assert.Equal(["first", "second", "reject", "third"], api.Requests.Select(request => request.Prompt));

        Assert.Null(api.Requests[0].SessionId);

        Assert.All(api.Requests.Skip(1), request => Assert.Equal(api.SessionId, request.SessionId));

        Assert.Equal(1, api.Peak);

        string transcript = TerminalTextSanitizer.SanitizeBlock(terminal.Output.ToString());

        Assert.Equal(1, transcript.Split(Logo).Length - 1);

        int cursor = 0;

        foreach (string part in new[] { "You › first", "Arcanum › one", "You › second", "Arcanum › two",
            "You › reject", "try again", "You › third", "Arcanum › three", "You › /quit" })
        {
            int found = transcript.IndexOf(part, StringComparison.Ordinal);

            Assert.True(found >= cursor, $"Missing or out of order: {part} in {transcript}");

            Assert.Equal(found, transcript.LastIndexOf(part, StringComparison.Ordinal));

            cursor = found + part.Length;
        }
    }

    [Fact]
    public async Task Resume_prints_the_banner_before_saved_history_and_binds_the_next_request()
    {
        using HostApi api = new();

        Terminal terminal = new(12, "third\n/exit\n");

        Assert.Equal(0, await LaunchAsync(api, terminal, resume: true));

        string transcript = TerminalTextSanitizer.SanitizeBlock(terminal.Output.ToString());

        Assert.Matches(@"(?s)^shell\n▄▀█.*You › earlier.*Arcanum › saved.*You › third.*Arcanum › three", transcript);

        Assert.Equal(api.SessionId, Assert.Single(api.Requests).SessionId);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 130)]
    public async Task Terminal_failure_or_cancellation_unwinds_the_prompt_and_owned_host(bool cancel, int expected)
    {
        using HostApi api = new() { OwnsHost = true };

        using CancellationTokenSource stop = new();

        int polls = 0;

        Terminal terminal = new(12, "")
        {
            OnPoll = () =>
            {
                if (++polls == 1)
                {
                    return false;
                }

                if (!cancel)
                {
                    throw new IOException("Input detached.");
                }

                stop.Cancel();

                return false;
            },
        };

        Assert.Equal(expected, await LaunchAsync(api, terminal, cancellationToken: stop.Token));

        Assert.Equal(1, api.QuitCount);

        Assert.Empty(api.Requests);

        Assert.StartsWith("shell\n" + Logo, terminal.Transcript);

        Assert.DoesNotContain("Enter send", terminal.Transcript);

        Assert.DoesNotContain("─────", terminal.Transcript);
    }

    [Fact]
    public async Task Failed_startup_leaves_the_shell_untouched()
    {
        using HostApi api = new() { FailLaunch = true };

        Terminal terminal = new(12, "unexpected\n");

        Assert.Equal((int)CliExitCode.NetworkError, await LaunchAsync(api, terminal));

        Assert.Equal("shell\n", terminal.Output.ToString());

        Assert.Equal(0, api.QuitCount);
    }

    private static async Task<int> LaunchAsync(HostApi api, Terminal terminal, bool color = false,
        bool resume = false, CancellationToken cancellationToken = default)
    {
        ServiceCollection services = new();

        CliApplicationFactory.ConfigureCliServices(services, new ConfigurationManager());

        services.AddSingleton<IArcanumServeLauncher>(api);

        services.AddSingleton<ILastSessionStore>(api);

        services.AddSingleton<ICliEnvironment>(new EnvironmentStub(color));

        services.AddSingleton(new ArcanumApiClient(api, ArcanumApiCredentialLeaseTestFactory.Create("test-key")));

        services.PostConfigure<ArcanumSettings>(settings =>
        {
            settings.DefaultModel = "fixture-model";

            settings.Providers = [new ProviderSettings { Name = "Local", Models = [new ModelEntry("fixture-model")] }];
        });

        await using ServiceProvider provider = services.BuildServiceProvider();

        CommandCenterHost host = Assert.IsType<CommandCenterHost>(provider.GetRequiredService<ICommandCenterHost>());

        return await host.RunCoreAsync(resume ? api.SessionId : null, terminal, cancellationToken);
    }

    private sealed record EnvironmentStub(bool ColorEnabled) : ICliEnvironment
    {
        public bool IsInteractive => true;

        public bool ShouldShowManaBar => false;
    }

    private sealed class Terminal(int rows, string keys) : ICliLineTerminal
    {
        private int _position;

        public StringBuilder Output { get; } = new("shell\n");

        public string? FirstScreen { get; private set; }

        public ConsoleColor? BackgroundColor { get; init; } = ConsoleColor.Black;

        public int Width => 80;

        public int CursorLeft => 0;

        public bool SupportsAnsi => true;

        public Func<bool>? OnPoll { get; init; }

        public bool ImmediateInput { get; init; }

        private bool _intercepting;

        public bool KeyAvailable
        {
            get
            {
                _intercepting = true;

                return OnPoll?.Invoke() ?? true;
            }
        }

        public string Transcript => string.Join('\n', _lines);

        private readonly List<string> _lines = ["shell", ""];

        private int _row = 1;

        public ConsoleKeyInfo ReadKey()
        {
            FirstScreen ??= string.Join('\n', _lines.TakeLast(rows));

            char c = keys[_position++];

            return new ConsoleKeyInfo(c, c == '\n' ? ConsoleKey.Enter : ConsoleKey.A, false, false, false);
        }

        // Model the prompt's vertical motion and erasure independently of the raw output.
        // A stale hint or a rule left in scrollback is visible even if the text was sent only once.
        public void Write(string text)
        {
            // A terminal in canonical echo mode can receive the first line as soon as
            // the prompt becomes visible. The first key poll switches to intercepted input.
            if (ImmediateInput && !_intercepting && text.Contains("You ›", StringComparison.Ordinal))
            {
                text += keys.Split('\n')[0];
            }

            Output.Append(text);

            string[] parts = text.Split("\e[");

            _lines[_row] += TerminalTextSanitizer.SanitizeBlock(parts[0]);

            foreach (string part in parts.Skip(1))
            {
                if (part.StartsWith("2A", StringComparison.Ordinal))
                {
                    _row -= 2;
                }
                else if (part.StartsWith("2B", StringComparison.Ordinal))
                {
                    _row += 2;
                }
                else if (part.StartsWith("2K", StringComparison.Ordinal))
                {
                    _lines[_row] = "";
                }
                else if (part.StartsWith("0J", StringComparison.Ordinal))
                {
                    _lines.RemoveRange(_row, _lines.Count - _row);

                    _lines.Add("");
                }
                else
                {
                    _lines[_row] += TerminalTextSanitizer.SanitizeBlock("\e[" + part);
                }
            }
        }

        public void WriteLine()
        {
            Output.Append('\n');

            if (++_row == _lines.Count)
            {
                _lines.Add("");
            }
        }
    }

    private sealed class HostApi : HttpMessageHandler, IHttpClientFactory, IArcanumServeLauncher, ILastSessionStore
    {
        private int _active;

        public bool OwnsHost { get; init; }

        public bool FailLaunch { get; init; }

        public int QuitCount { get; private set; }

        public int Peak { get; private set; }

        public Guid SessionId { get; } = Guid.NewGuid();

        public List<PingRequest> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("http://localhost:5001/") };

        public Task<ServeLaunchResult> EnsureRunningAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ServeLaunchResult(FailLaunch ? ServeLaunchStatus.Failed : OwnsHost ? ServeLaunchStatus.Started : ServeLaunchStatus.AlreadyRunning, HealthProbeState.Healthy, TimeSpan.Zero, null, null));

        public Guid? GetLastSessionId() => null;

        public Task<ArcanumClientMutationResult<CliContextDocument>> SaveSessionIdAsync(
            Guid id, Func<Guid, CancellationToken, Task<Result<bool>>> revalidateAsync, CancellationToken cancellationToken) =>
            Task.FromResult(ArcanumClientMutationResult<CliContextDocument>.Completed(CliContextDocument.Empty with { SessionId = id }));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;

            if (path == "/api/server/quit")
            {
                QuitCount++;

                return Json(JsonSerializer.Serialize(new ApiResponse<bool>(true, true, null), ArcanumJsonContext.Default.ApiResponseBoolean));
            }

            if (path == $"/api/sessions/{SessionId:D}")
            {
                SessionDetailDto detail = new(SessionId, null, "Session", "Active", 2, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, 0);

                return Json(JsonSerializer.Serialize(ApiResponse<SessionDetailDto>.FromResult(Result<SessionDetailDto>.Success(detail)),
                    ArcanumJsonContext.Default.ApiResponseSessionDetailDto));
            }

            if (path.EndsWith("/entries", StringComparison.Ordinal))
            {
                EntryDto[] entries =
                [
                    new(Guid.NewGuid(), SessionId, "assistant", "saved", null, null, DateTimeOffset.UtcNow),
                    new(Guid.NewGuid(), SessionId, "user", "earlier", null, null, DateTimeOffset.UtcNow),
                ];

                return Json(JsonSerializer.Serialize(ApiResponse<EntryDto[]>.FromResult(Result<EntryDto[]>.Success(entries)),
                    ArcanumJsonContext.Default.ApiResponseEntryDtoArray));
            }

            if (path != "/api/intelligence/ping-stream")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            int active = Interlocked.Increment(ref _active);

            try
            {
                Peak = Math.Max(active, Peak);

                PingRequest ping = JsonSerializer.Deserialize(await request.Content!.ReadAsStringAsync(cancellationToken),
                    ArcanumJsonContext.Default.PingRequest)!;

                Requests.Add(ping);

                await Task.Yield();

                string answer = ping.Prompt switch { "first" => "one", "second" => "two", _ => "three" };

                List<IntelligenceEvent> events = [];

                if (ping.Prompt == "reject")
                {
                    events.Add(new(IntelligenceEventType.Error, "try again"));
                }
                else
                {
                    if (ping.SessionId is null)
                    {
                        events.Add(new(IntelligenceEventType.SessionBound, "bound", SessionId.ToString("D")));
                    }

                    events.Add(new(IntelligenceEventType.Token, "", answer));

                    events.Add(new(IntelligenceEventType.Result, "done", answer));
                }

                string body = string.Join('\n', events.Select(evt => JsonSerializer.Serialize(evt, ArcanumJsonContext.Default.IntelligenceEvent)));

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body + "\n", Encoding.UTF8, "application/x-ndjson") };
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
