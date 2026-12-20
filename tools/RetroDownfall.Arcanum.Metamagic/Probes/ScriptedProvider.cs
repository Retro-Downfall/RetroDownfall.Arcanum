using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Loopback streaming fixture shared by interrupted replay and guarded build checks.</summary>
internal sealed class ScriptedProvider : IAsyncDisposable
{
    internal delegate Task<JsonObject> Respond(JsonObject request, int results, int ordinal, CancellationToken token);

    private readonly WebApplication app;

    private readonly List<int> sends = [];

    internal string? Error { get; private set; }

    internal int Port => new Uri(app.Urls.Single()).Port;

    internal int[] Sends
    {
        get { lock (sends) return [.. sends]; }
    }

    private ScriptedProvider(string model, Respond respond, Func<string, Task<JsonObject?>>? management, int limit)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());

        builder.Logging.ClearProviders();

        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);

            options.Limits.MaxRequestBodySize = Transport.ContentLimit;
        });

        app = builder.Build();

        app.Run(context => HandleAsync(context, model, respond, management, limit));
    }

    internal static async Task<ScriptedProvider> StartAsync(string model, Respond respond, CancellationToken token,
        Func<string, Task<JsonObject?>>? management = null, int limit = 4)
    {
        var server = new ScriptedProvider(model, respond, management, limit);

        try
        {
            await server.app.StartAsync(token);

            return server;
        }
        catch
        {
            await server.DisposeAsync();

            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();

        await app.DisposeAsync();
    }

    internal static JsonObject Properties(JsonObject request, string name) => request["tools"]!.AsArray()
        .Select(t => t!["function"]!).Single(f => f["name"].Text() == name)["parameters"]!["properties"]!.AsObject();

    internal static JsonObject Call(string id, string name, JsonObject arguments) => new()
    {
        ["role"] = "assistant",
        ["tool_calls"] = new JsonArray(new JsonObject
        {
            ["index"] = 0, ["id"] = id, ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = name, ["arguments"] = Compact(arguments) },
        }),
    };

    internal static JsonObject Answer(string value) => new() { ["role"] = "assistant", ["content"] = value };

    private async Task HandleAsync(HttpContext context, string model, Respond respond,
        Func<string, Task<JsonObject?>>? management, int limit)
    {
        try
        {
            var token = context.RequestAborted;

            if (management is not null && HttpMethods.IsGet(context.Request.Method)
                && context.Request.Path.Value is "/api/version" or "/api/ps")
            {
                var result = await management(context.Request.Path.Value);

                if (result is null) context.Response.StatusCode = 503;
                else
                {
                    context.Response.ContentType = "application/json";

                    await context.Response.WriteAsync(Compact(result), token);
                }

                return;
            }

            // Wizard discovers the configured model before the first chat. Discovery neither
            // enters the scripted turn nor consumes a physical inference slot.
            if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path == "/v1/models")
            {
                var entry = new JsonObject
                {
                    ["id"] = model, ["object"] = "model", ["created"] = 1, ["owned_by"] = "fixture"
                };

                var catalog = new JsonObject { ["object"] = "list", ["data"] = new JsonArray(entry) };

                context.Response.ContentType = "application/json";

                await context.Response.WriteAsync(Compact(catalog), token);

                return;
            }

            Require(context.Request.Method == "POST" && context.Request.Path == "/v1/chat/completions", "providerRequest");

            using var reader = new StreamReader(context.Request.Body, new UTF8Encoding(false, true));

            var request = Parse(await reader.ReadToEndAsync(token));

            int count = request["messages"]!.AsArray().Count(m => m!["role"].Text() == "tool");

            int ordinal;

            lock (sends)
            {
                sends.Add(count);

                ordinal = sends.Count;
            }

            Require(ordinal <= limit && request["model"].Text() == model && request["stream"].Yes(), "providerSequence");

            var delta = await respond(request, count, ordinal, token);

            string Chunk(JsonObject message, string? reason) => "data: " + Compact(new JsonObject
            {
                ["id"] = "metamagic-fixture", ["created"] = 1, ["object"] = "chat.completion.chunk", ["model"] = model,
                ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = message, ["finish_reason"] = reason }),
            }) + "\n\n";

            string finish = delta.ContainsKey("tool_calls") ? "tool_calls" : "stop";

            var bytes = Encoding.UTF8.GetBytes(Chunk(delta, null) + Chunk([], finish) + "data: [DONE]\n\n");

            context.Response.ContentType = "text/event-stream";

            context.Response.ContentLength = bytes.Length;

            await context.Response.Body.WriteAsync(bytes, token);
        }
        catch (Exception error) when (ProbeEvidence.Missing(error) || error is TimeoutException)
        {
            Error = error is InvalidDataException ? error.Message : "providerRequest";

            if (!context.Response.HasStarted) context.Response.StatusCode = 400;
        }
    }
}
