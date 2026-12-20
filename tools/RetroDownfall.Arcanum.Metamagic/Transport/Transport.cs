using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal interface IProbe
{
    (Dictionary<string, string> Files, string Prompt) Fixture(string marker);

    void Configure(JsonObject configuration, string model) { }

    JsonObject? Manifest => null;

    int? Displaced => null;

    int? Fallback => null;

    Func<bool>? Fence => null;

    bool AllowReply(JsonObject item) => true;

    JsonObject Observe(JsonObject request, string marker);

    void CaptureStages(JsonObject raw, JsonArray rows) => raw["logs"] = rows.DeepClone();

    (JsonObject Checks, JsonObject Costs) InspectArm(JsonObject raw, string mode, string marker,
        byte[] witness, Func<string, JsonObject> fetch);

    JsonObject? Embedding(JsonObject request) => null;

    Task IndexAsync(int port, string key, string session, CancellationToken token) => Task.CompletedTask;
}

internal sealed class InstalledHost(Process process, int port, string key, JsonObject meta) : IAsyncDisposable
{
    internal int Port { get; } = port;

    internal string Key { get; } = key;

    internal JsonObject Meta { get; } = meta;

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);

                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally
        {
            process.Dispose();
        }
    }
}

internal static partial class Transport
{
    internal const int ContentLimit = 16 * 1024 * 1024;

    internal static JsonNode UniqueJson(string text) =>
        JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })
            ?? throw new InvalidDataException("missingJson");

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);

        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static string BinaryDigest(string path)
    {
        var file = new FileInfo(path);

        Require(file.Exists && file.LinkTarget is null && !OperatingSystem.IsWindows() &&
            (file.UnixFileMode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0,
            "apphostPath");

        Require(!file.Directory!.EnumerateFileSystemInfos().Any(info =>
            info.Name.Equals("RetroDownfall.Arcanum.Cli.dll", StringComparison.OrdinalIgnoreCase) ||
            info.Name.Contains("hostfxr", StringComparison.OrdinalIgnoreCase) ||
            info.Name.Contains("hostpolicy", StringComparison.OrdinalIgnoreCase)), "managedClosure");

        using var stream = file.OpenRead();

        Span<byte> magic = stackalloc byte[4];

        stream.ReadExactly(magic);

        Require(BinaryPrimitives.ReadUInt32BigEndian(magic) is 0xfeedface or 0xfeedfacf or 0xcefaedfe or 0xcffaedfe
            or 0xcafebabe or 0xcafebabf or 0xbebafeca or 0xbfbafeca, "nativeApphost");

        stream.Position = 0;

        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    internal static HttpClient Client(int port, string? key = null, int timeout = 240)
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(timeout),
            MaxResponseContentBufferSize = ContentLimit
        };

        if (key is not null)
        {
            client.DefaultRequestHeaders.Add("X-Arcanum-Key", key);
        }

        return client;
    }

    internal static async Task<JsonNode> PayloadAsync(int port, string path, string? key, CancellationToken token,
        JsonNode? value = null, int timeout = 30)
    {
        using var client = Client(port, key, timeout);

        using var request = new HttpRequestMessage(value is null ? HttpMethod.Get : HttpMethod.Post, path);

        if (value is not null)
        {
            request.Content = new StringContent(Compact(value), Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request, token);

        Require(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created, $"apiStatus{(int)response.StatusCode}");

        var envelope = UniqueJson(await response.Content.ReadAsStringAsync(token));

        if (key is null)
        {
            return envelope;
        }

        Require(envelope["isSuccess"].Flag(), "apiEnvelope");

        return envelope["data"] ?? throw new InvalidDataException("apiData");
    }

    internal static async Task<(int Status, string Work, JsonArray Frames)> PingAsync(
        InstalledHost host, JsonObject request, CancellationToken token, int timeout = 240)
    {
        using var client = Client(host.Port, host.Key, timeout);

        using var content = new StringContent(Compact(request), Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/api/intelligence/ping-stream", content, token);

        var work = response.Headers.TryGetValues("X-Arcanum-Work-Id", out var identifiers) ? identifiers.Single() : "";

        var frames = new JsonArray();

        using var reader = new StringReader(await response.Content.ReadAsStringAsync(token));

        while (reader.ReadLine() is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                frames.Add(UniqueJson(line));
            }
        }

        return ((int)response.StatusCode, work, frames);
    }

    internal static JsonObject Configuration(int upstream, int port, string model, string workspace, int context, string? effort)
    {
        string[] disabled =
        [
            "apprentices", "lexicon", "archiveSearch", "metrics", "scrying", "workspaceChecks", "annals", "covenant",
            "agentMemoryRecall", "clientTools", "attachments", "saga", "embeddings", "longRest", "tapestry", "webBrowsing",
            "conclave", "codebaseRetrieval", "attachmentRetrieval", "semanticSpellRouting", "sessionSearch"
        ];

        var features = new JsonObject();

        foreach (string name in disabled)
        {
            features[name] = false;
        }

        var origin = $"http://127.0.0.1:{upstream}";

        var entry = new JsonObject { ["name"] = model, ["supportsTools"] = true };

        if (!string.IsNullOrEmpty(effort))
        {
            entry["reasoning"] = new JsonObject { ["wireDialect"] = "standard" };
        }

        const string runtime = "metamagic-loopback";

        return new JsonObject
        {
            ["Arcanum"] = new JsonObject
            {
                ["host"] = new JsonObject { ["port"] = port },
                ["defaultModel"] = model,
                ["localRuntimes"] = new JsonArray(new JsonObject
                {
                    ["id"] = runtime, ["adapter"] = "ollama", ["managementEndpoint"] = origin
                }),
                ["providers"] = new JsonArray(new JsonObject
                {
                    ["name"] = runtime, ["type"] = "OpenAICompatible", ["endpoint"] = origin + "/v1",
                    ["localRuntimeId"] = runtime, ["contextWindowLimit"] = context,
                    ["credentialEnvironmentVariable"] = "ARCANUM_METAMAGIC_FIXTURE_KEY",
                    ["models"] = new JsonArray(entry)
                }),
                ["features"] = features,
                ["workspaces"] = new JsonObject { ["defaultRoot"] = workspace },
                ["security"] = new JsonObject { ["campaignRoots"] = new JsonArray(workspace) }
            }
        };
    }

    // Resolve each path component before comparing the server's profile. macOS aliases /var to /private/var.
    internal static string CanonicalPath(string path)
    {
        string full = Path.GetFullPath(path);

        string current = Path.GetPathRoot(full)!;

        foreach (var component in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = new DirectoryInfo(Path.Combine(current, component));

            current = directory.ResolveLinkTarget(true)?.FullName ?? directory.FullName;
        }

        return current;
    }

    internal static async Task<InstalledHost> StartAsync(string executable, string temp, string profile,
        string workspace, int port, string mode, JsonObject configuration, CancellationToken token,
        byte[]? witness = null, string? snapshot = null, string? publicKey = null, JsonObject? manifest = null,
        int? displaced = null, int? fallback = null)
    {
        var start = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            WorkingDirectory = workspace,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            ArgumentList = { "serve", "--plain" }
        };

        var env = start.Environment;

        env.Clear();

        env["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin";

        env["TMPDIR"] = temp;

        env["DOTNET_ENVIRONMENT"] = env["ASPNETCORE_ENVIRONMENT"] = "Testing";

        env["ARCANUM_TEST_HOME"] = new DirectoryInfo(profile).Parent!.Parent!.FullName;

        env["ARCANUM_TEST_IN_MEMORY_CREDENTIALS"] = "1";

        env["ARCANUM_METAMAGIC_FIXTURE_KEY"] = "local-qualification-only";

        env["ARCANUM_NO_AUTO_SERVE"] = "1";

        if (mode == "search-v2")
        {
            env["ARCANUM_METAMAGIC_MANIFEST"] = Compact(manifest ?? throw new InvalidDataException("manifest"));
        }

        if (displaced.HasValue && fallback.HasValue)
        {
            env["ARCANUM_METAMAGIC_TRAINING_DISPLACED_TOKENS"] = displaced.Value.ToString();

            env["ARCANUM_METAMAGIC_TRAINING_FALLBACK_TOKENS"] = fallback.Value.ToString();
        }

        if (witness is not null)
        {
            env["ARCANUM_METAMAGIC_WITNESS_KEY"] = Convert.ToHexStringLower(witness);
        }

        if (snapshot is not null)
        {
            env["ARCANUM_METAMAGIC_FIXTURE_SNAPSHOT"] = snapshot;
        }

        if (publicKey is not null)
        {
            env["ARCANUM_METAMAGIC_GRADER_PUBLIC_KEY"] = publicKey;
        }

        if (mode != "ordinary")
        {
            env["ARCANUM_METAMAGIC_QUALIFICATION"] = mode;

            env["ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE"] = workspace;
        }

        Directory.CreateDirectory(profile);

        await File.WriteAllTextAsync(Path.Combine(profile, "arcanum.json"), Compact(configuration), token);

        var process = Process.Start(start) ?? throw new InvalidDataException("hostLaunch");

        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Capture(object sender, DataReceivedEventArgs data)
        {
            if (data.Data?.Trim() is { Length: 44 } candidate &&
                Convert.TryFromBase64String(candidate, stackalloc byte[32], out int size) && size == 32)
            {
                ready.TrySetResult(candidate);
            }
        }

        try
        {
            process.StandardInput.Close();

            process.OutputDataReceived += Capture;

            process.ErrorDataReceived += Capture;

            process.BeginOutputReadLine();

            process.BeginErrorReadLine();

            long started = Stopwatch.GetTimestamp();

            while (Stopwatch.GetElapsedTime(started).TotalSeconds < 45)
            {
                token.ThrowIfCancellationRequested();

                Require(!process.HasExited, "hostExited");

                if (ready.Task.IsCompletedSuccessfully)
                {
                    string key = await ready.Task;

                    JsonObject meta;

                    try
                    {
                        meta = (await PayloadAsync(port, "/api/meta", key, token, timeout: 1)).AsObject();
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or
                        TaskCanceledException or InvalidDataException or JsonException)
                    {
                        await Task.Delay(100, token);

                        continue;
                    }

                    Require(meta["processId"].Number() == process.Id, "hostIdentity");

                    Require(meta["nativeAot"].Flag() && meta["runtimeIdentifier"].Text() == "osx-arm64", "nativeAot");

                    Require(CanonicalPath(meta["grimoireDirectory"].Text()) == CanonicalPath(profile), "profileIdentity");

                    return new InstalledHost(process, port, key, meta);
                }

                await Task.Delay(100, token);
            }

            throw new InvalidDataException("hostReadiness");
        }
        catch
        {
            await new InstalledHost(process, port, "", new JsonObject()).DisposeAsync();

            throw;
        }
    }
}
