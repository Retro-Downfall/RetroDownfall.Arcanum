using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static RetroDownfall.Arcanum.Metamagic.Transport;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Bounded, loopback-only observation of one disposable provider. No host keys or raw messages in reports.</summary>
internal sealed class ProviderProxy : IAsyncDisposable
{
    private readonly WebApplication _app;

    private readonly HttpClient _upstream;

    private readonly string _model;

    private readonly string _marker;

    private readonly bool _observe;

    private readonly JsonArray? _proposer;

    private readonly IProbe? _probe;

    private readonly Func<bool>? _fence;

    internal int Port => new Uri(_app.Urls.Single()).Port;

    internal JsonArray Sends { get; } = [];

    private ProviderProxy(int upstream, string model, string marker, Func<bool>? fence, JsonArray? proposer,
        bool observe, IProbe? probe, int timeout)
    {
        _model = model;

        _marker = marker;

        _fence = fence ?? probe?.Fence;

        _proposer = proposer;

        _observe = observe;

        _probe = probe;

        _upstream = Client(upstream, timeout: timeout);

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());

        builder.Logging.ClearProviders();

        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);

            options.Limits.MaxRequestBodySize = ContentLimit;
        });

        _app = builder.Build();

        _app.Run(HandleAsync);
    }

    internal static async Task<ProviderProxy> StartAsync(int upstream, string model, string marker, CancellationToken token,
        Func<bool>? fence = null, JsonArray? proposer = null, bool observe = false, IProbe? probe = null, int timeout = 240)
    {
        var proxy = new ProviderProxy(upstream, model, marker, fence, proposer, observe, probe, timeout);

        try
        {
            await proxy._app.StartAsync(token);

            return proxy;
        }
        catch
        {
            await proxy.DisposeAsync();

            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _upstream.Dispose();

        await _app.StopAsync();

        await _app.DisposeAsync();
    }

    internal static JsonObject Attempt() => new()
    {
        ["prior_results"] = -1, ["leaked_marker"] = false, ["status"] = 0, ["proposal"] = false,
        ["reply_calls"] = new JsonArray(), ["usage"] = null, ["rejected"] = true, ["unreadable"] = false, ["refused"] = false
    };

    internal static void ObserveV1(JsonObject attempt, JsonObject reply, string model)
    {
        Require(reply["modelNames"]!.AsArray().All(m => m.Text() == model), "replyModelMismatch");

        if (reply["usage"] is JsonObject usage)
        {
            var fields = new JsonObject();

            foreach (string name in new[] { "prompt_tokens", "completion_tokens", "total_tokens" })
            {
                fields[name] = usage[name] is null ? null : Integer(usage[name]) is null ? -1 : usage[name]!.DeepClone();
            }

            long? cached = Integer((usage["prompt_tokens_details"] as JsonObject)?["cached_tokens"]);

            long? reasoning = Integer((usage["completion_tokens_details"] as JsonObject)?["reasoning_tokens"]);

            fields["cached_tokens"] = cached >= 0 ? cached : null;

            fields["reasoning_tokens"] = reasoning >= 0 ? reasoning : null;

            attempt["usage"] = fields;
        }

        foreach (var call in reply["toolCalls"]!.AsArray())
        {
            var args = call!["arguments"]?.AsObject().Copy() ?? throw new InvalidDataException("arguments");

            args.Remove("metamagic", out var plan);

            bool proposal = JsonNode.DeepEquals(plan, ReadProof.Proposal);

            string kind = "other";

            if (call["name"].Text() == "read_file")
            {
                if (JsonNode.DeepEquals(args, ReadProof.Ready) && (plan is null || proposal))
                {
                    kind = "ready";

                    attempt["proposal"] = proposal;
                }
                else if (JsonNode.DeepEquals(args, ReadProof.Result) && plan is null)
                {
                    kind = "result";
                }
            }

            attempt["reply_calls"]!.AsArray().Add((JsonNode)kind);
        }
    }

    internal static JsonObject ProposerPayload(JsonObject request, JsonArray authorized)
    {
        var messages = request["messages"]!.AsArray();

        Require(authorized.Count > 0 && messages.Count >= authorized.Count &&
            authorized.Select((item, i) => JsonNode.DeepEquals(item, messages[messages.Count - authorized.Count + i])).All(b => b),
            "proposerIsolation");

        var choices = UniqueJson(authorized[^1]!["content"].Text())["choices"]!.AsArray().DeepClone().AsArray();

        choices.Add((JsonNode)"abstain");

        var schema = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray("choice"),
            ["properties"] = new JsonObject { ["choice"] = new JsonObject { ["type"] = "string", ["enum"] = choices } }
        };

        var body = new JsonObject
        {
            ["model"] = request["model"].Text(), ["messages"] = authorized.DeepClone(), ["temperature"] = 0, ["seed"] = 449,
            ["max_tokens"] = 64, ["reasoning_effort"] = "none", ["stream"] = IsTrue(request["stream"]),
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "edit", ["strict"] = true, ["schema"] = schema }
            }
        };

        if (body["stream"].Flag()) body["stream_options"] = new JsonObject { ["include_usage"] = true };

        return body;
    }

    private bool SafeReply(JsonObject item)
    {
        if (_observe) return _probe?.AllowReply(item) ?? true;

        if (_fence is null && _proposer is null) return true;

        var calls = item["reply_calls"]!.AsArray();

        return !IsTrue(item["unreadable"]) && !IsTrue(item["leaked_marker"]) &&
            (calls.Count == 0 || (_proposer is null && calls.Count == 1 &&
                ((item["prior_results"].Number() == 0 && calls[0].Text() == "ready") ||
                (item["prior_results"].Number() == 1 && calls[0].Text() == "result" && !IsTrue(item["proposal"])))));
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;

        string path = request.Path.Value ?? "";

        var token = context.RequestAborted;

        JsonObject? item = null;

        long started = Stopwatch.GetTimestamp();

        try
        {
            if (HttpMethods.IsGet(request.Method))
            {
                if (path is "/v1/models" or "/api/version" or "/api/ps" or "/api/tags")
                {
                    await ForwardAsync(context, path, null, null, started);
                }
                else
                {
                    context.Response.StatusCode = 404;
                }

                return;
            }

            if (!HttpMethods.IsPost(request.Method))
            {
                context.Response.StatusCode = 405;

                return;
            }

            bool embedding = path == "/v1/embeddings" && _probe is not null;

            if (!embedding)
            {
                item = _observe
                    ? new JsonObject { ["attempted"] = false, ["forwarded"] = false, ["status"] = null }
                    : Attempt();

                lock (Sends)
                {
                    Sends.Add((JsonNode)item);

                    if (path != "/v1/chat/completions" || Sends.Count > (_proposer is null ? 8 : 1))
                    {
                        item["rejected"] = true;

                        item["status"] = context.Response.StatusCode = path == "/v1/chat/completions" ? 429 : 403;

                        return;
                    }
                }
            }

            Require(request.ContentLength is > 0 and <= ContentLimit, "requestLimit");

            byte[] body = new byte[(int)request.ContentLength.Value];

            await request.Body.ReadExactlyAsync(body, token);

            var doc = Parse(new UTF8Encoding(false, true).GetString(body));

            if (embedding)
            {
                var response = _probe!.Embedding(doc) ?? throw new InvalidDataException("embedding");

                context.Response.ContentType = "application/json";

                await context.Response.WriteAsync(Compact(response), token);

                return;
            }

            var prior = doc["messages"]!.AsArray().Count(msg => AsText(msg?["role"]) == "tool");

            bool exposed = _marker.Length > 0 && body.AsSpan().IndexOf(Encoding.UTF8.GetBytes(_marker)) >= 0;

            if (_observe)
            {
                item!["requestBytes"] = body.Length;

                item["priorToolResults"] = prior;

                item["markerPresent"] = exposed;

                var declaration = doc["tools"]?.AsArray().Select(t => t?["function"])
                    .FirstOrDefault(f => AsText(f?["name"]) == "read_file");

                item["metamagicDeclaration"] = declaration?["parameters"]?["properties"]?["metamagic"]?.DeepClone();

                if (_probe is not null)
                {
                    foreach (var field in _probe.Observe(doc, _marker)) item[field.Key] = field.Value?.DeepClone();
                }
            }
            else
            {
                item!["prior_results"] = prior;

                item["leaked_marker"] = prior < 2 && exposed;
            }

            Require(doc["model"].Text() == _model, "providerModel");

            if (_proposer is not null) body = Encoding.UTF8.GetBytes(Compact(ProposerPayload(doc, _proposer)));

            if (_fence?.Invoke() == false)
            {
                item["rejected"] = true;

                context.Response.StatusCode = 403;

                return;
            }

            if (_observe) item["attempted"] = true;
            else item["rejected"] = false;

            started = Stopwatch.GetTimestamp();

            await ForwardAsync(context, path, body, item, started);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (item is not null)
            {
                if (_observe) item["error"] = "transportOrObservation";
                else item["status"] = 502;
            }

            if (!context.Response.HasStarted) context.Response.StatusCode = path == "/v1/embeddings" ? 400 : 502;
        }
        finally
        {
            if (_observe && item is not null) item["elapsedMilliseconds"] = Milliseconds(started);
        }
    }

    private static long Milliseconds(long started) => (long)Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds);

    private async Task ForwardAsync(HttpContext context, string path, byte[]? body, JsonObject? item, long started)
    {
        using var message = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);

        if (body is not null)
        {
            message.Content = new ByteArrayContent(body);

            message.Content.Headers.ContentType = new("application/json");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);

        timeout.CancelAfter(_upstream.Timeout);

        using var response = await _upstream.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

        string kind = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";

        if (item is not null)
        {
            if (_observe) item["forwarded"] = true;

            item["status"] = (int)response.StatusCode;
        }

        using var buffer = new MemoryStream();

        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);

            byte[] block = new byte[16384];

            int lineStart = 0;

            bool timing = item?["wire"] is not null && kind.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase);

            while (await stream.ReadAsync(block, timeout.Token) is int count && count != 0)
            {
                Require(buffer.Length + count <= ContentLimit, "responseLimit");

                int offset = (int)buffer.Length;

                buffer.Write(block, 0, count);

                if (!timing) continue;

                for (int i = 0; i < count; i++)
                {
                    if (block[i] != '\n') continue;

                    if (HasToken(buffer.GetBuffer().AsSpan(lineStart, offset + i - lineStart)))
                    {
                        item!["firstTokenMs"] = Milliseconds(started);

                        timing = false;

                        break;
                    }

                    lineStart = offset + i + 1;
                }
            }
        }
        catch
        {
            if (_observe && item is not null) item["incomplete"] = true;

            throw;
        }
        finally
        {
            if (item is not null)
            {
                try
                {
                    var reply = ProviderReply(buffer.ToArray(), kind);

                    if (_observe) item["reply"] = reply;
                    else ObserveV1(item, reply, _model);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // Parsing is passive. Never provoke an inference retry because an observation was unreadable.
                    item[_observe ? "observationError" : "unreadable"] = true;
                }
            }
        }

        if (item is not null && (_fence?.Invoke() == false || (response.StatusCode == HttpStatusCode.OK && !SafeReply(item))))
        {
            item["refused"] = true;

            context.Response.StatusCode = 403;

            return;
        }

        context.Response.StatusCode = (int)response.StatusCode;

        context.Response.ContentType = kind;

        context.Response.ContentLength = buffer.Length;

        await context.Response.Body.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), context.RequestAborted);
    }

    private static bool HasToken(ReadOnlySpan<byte> line)
    {
        if (!line.StartsWith("data:"u8)) return false;

        try
        {
            var choices = Parse(Encoding.UTF8.GetString(line[5..]))["choices"] as JsonArray;

            return choices?.Any(c => c?["delta"] is JsonObject delta &&
                (AsText(delta["content"])?.Length > 0 || AsText(delta["reasoning"])?.Length > 0 ||
                 AsText(delta["reasoning_content"])?.Length > 0 || delta["tool_calls"] is JsonArray { Count: > 0 })) == true;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }
}
