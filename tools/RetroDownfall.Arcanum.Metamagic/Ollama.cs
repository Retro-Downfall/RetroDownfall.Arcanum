using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Own a fresh server per observation. Never load or evict weights in the user's server.</summary>
internal sealed class Ollama : IAsyncDisposable
{
    private readonly DirectoryInfo _home;

    private readonly Process _process;

    internal int Port { get; }

    internal string Binary { get; }

    internal string Model { get; private set; } = "";

    internal string Digest { get; private set; } = "";

    internal string Version { get; private set; } = "";

    internal static (string Model, string Digest) Pin(JsonArray tags, string model, string? digest)
    {
        var matches = tags.OfType<JsonObject>().Where(tag =>
            string.Equals(tag["name"].Text(), model, StringComparison.OrdinalIgnoreCase)).ToArray();

        Require(matches.Length == 1, "ambiguousModel");

        string actual = matches[0]["digest"].Text();

        Require(actual.Length == 64 && actual.All(char.IsAsciiHexDigitLower) && (digest is null || digest == actual), "modelChanged");

        return (matches[0]["name"].Text(), actual);
    }

    private Ollama(CliOptions args, int context)
    {
        string models = Path.GetFullPath(args.Get("models") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollama", "models"));

        Require(Directory.Exists(models) && context > 0, "models");

        string path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified).Select(folder => Path.Join(folder, "ollama")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("ollama");

        Binary = File.ResolveLinkTarget(path, true)?.FullName ?? path;

        Port = Transport.FreePort();

        _home = Directory.CreateTempSubdirectory("metamagic-provider-");

        var start = new ProcessStartInfo(Binary)
        {
            WorkingDirectory = _home.FullName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "serve" },
        };

        var variables = start.Environment;

        variables.Clear();

        variables["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin";

        variables["HOME"] = variables["TMPDIR"] = _home.FullName;

        variables["OLLAMA_HOST"] = $"127.0.0.1:{Port}";

        variables["OLLAMA_MODELS"] = models;

        variables["OLLAMA_NO_CLOUD"] = variables["OLLAMA_NOPRUNE"] = variables["OLLAMA_NUM_PARALLEL"] = "1";

        variables["OLLAMA_CONTEXT_LENGTH"] = context.ToString(CultureInfo.InvariantCulture);

        try
        {
            _process = Process.Start(start) ?? throw new IOException("ollama");
        }
        catch
        {
            _home.Delete(true);

            throw;
        }
    }

    internal static async Task<Ollama> StartAsync(CliOptions args, CancellationToken token, int context = 32768)
    {
        Require(OperatingSystem.IsMacOS() && args.Has("live") && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")), "localLiveOnly");

        var model = args.Required("model");

        token.ThrowIfCancellationRequested();

        var server = new Ollama(args, context);

        try
        {
            server._process.BeginOutputReadLine();

            server._process.BeginErrorReadLine();

            var elapsed = Stopwatch.StartNew();

            while (true)
            {
                token.ThrowIfCancellationRequested();

                Require(!server._process.HasExited && elapsed.Elapsed < TimeSpan.FromSeconds(30), "providerUnavailable");

                try
                {
                    server.Version = (await Transport.PayloadAsync(server.Port, "/api/version", null, token, timeout: 1))["version"].Text();

                    break;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
                {
                    await Task.Delay(100, token);
                }
            }

            var loaded = await Transport.PayloadAsync(server.Port, "/api/ps", null, token, timeout: 3);

            Require(loaded["models"] is JsonArray { Count: 0 }, "warmProvider");

            (server.Model, server.Digest) = await server.ReadPinAsync(model, args.Get("model-digest"), token);

            Require(!args.Has("version") || server.Version == args.Required("version"), "providerChanged");

            return server;
        }
        catch
        {
            await server.DisposeAsync();

            throw;
        }
    }

    private async Task<(string, string)> ReadPinAsync(string model, string? digest, CancellationToken token)
    {
        var tags = await Transport.PayloadAsync(Port, "/api/tags", null, token);

        Require(!_process.HasExited, "providerUnavailable");

        return Pin(tags["models"]!.AsArray(), model, digest);
    }

    internal async Task VerifyAsync(CancellationToken token) => _ = await ReadPinAsync(Model, Digest, token);

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                try
                {
                    _process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (_process.HasExited) { }
            }

            await _process.WaitForExitAsync();
        }
        finally
        {
            _process.Dispose();

            _home.Delete(true);
        }
    }
}
