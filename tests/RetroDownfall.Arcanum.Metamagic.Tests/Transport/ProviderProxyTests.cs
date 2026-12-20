using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace RetroDownfall.Arcanum.Metamagic;

public sealed class ProviderProxyTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(22)]
    [InlineData(63)]
    public void StreamingFragmentsReconstructTheExactProposal(int split)
    {
        var expected = ReadProof.Ready;

        expected["metamagic"] = ReadProof.Proposal;

        var raw = expected.ToJsonString();

        var frames = new[]
        {
            Chunk("call_1", "read_", raw[..split]),
            Chunk("", "file", raw[split..]),
            """{"choices":[],"usage":{"total_tokens":49}}""",
            "[DONE]"
        };

        byte[] body = Encoding.UTF8.GetBytes(string.Concat(frames.Select(s => $"data: {s}\r\n\r\n")));

        var reply = Transport.ProviderReply(body, "text/event-stream; charset=utf-8");

        var call = Assert.Single(reply["toolCalls"]!.AsArray())!;

        Assert.Equal("call_1", call["id"]!.GetValue<string>());

        Assert.Equal("read_file", call["name"]!.GetValue<string>());

        Assert.True(JsonNode.DeepEquals(expected, call["arguments"]));

        var attempt = ProviderProxy.Attempt();

        ProviderProxy.ObserveV1(attempt, reply, "sample");

        Assert.True(attempt["proposal"]!.GetValue<bool>());

        Assert.Equal("ready", attempt["reply_calls"]![0]!.GetValue<string>());

        Assert.Equal(49, attempt["usage"]!["total_tokens"]!.GetValue<int>());

        Assert.Throws<InvalidDataException>(() => ProviderProxy.ObserveV1(attempt, reply, "foreign"));
    }

    [Fact]
    public void AmbiguousArgumentsNeverPassTheObserver()
    {
        var frame = Chunk("a", "read_file", """{"a":1,"a":2}""");

        var reply = Transport.ProviderReply(Encoding.UTF8.GetBytes(frame), "application/json");

        Assert.Null(reply["toolCalls"]![0]!["arguments"]);

        Assert.NotNull(reply["toolCalls"]![0]!["argumentsError"]);
    }

    [Fact]
    public void ProposerOnlyForwardsAuthorizedMessagesAndNoTools()
    {
        var messages = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = """{"choices":["one"]}""" });

        var request = new JsonObject
        {
            ["model"] = "sample",
            ["messages"] = new JsonArray(new JsonObject { ["content"] = "private" }, messages[0]!.DeepClone()),
            ["tools"] = new JsonArray("private"),
            ["stream"] = true
        };

        var payload = ProviderProxy.ProposerPayload(request, messages);

        Assert.DoesNotContain("private", payload.ToJsonString());

        Assert.True(JsonNode.DeepEquals(messages, payload["messages"]));

        Assert.True(payload["stream_options"]!["include_usage"]!.GetValue<bool>());

        Assert.Equal("abstain", payload["response_format"]!["json_schema"]!["schema"]!["properties"]!["choice"]!["enum"]![1]!.GetValue<string>());

        request["messages"]![1]!["content"] = "changed";

        Assert.Throws<InvalidDataException>(() => ProviderProxy.ProposerPayload(request, messages));
    }

    [Fact]
    public async Task LostFenceStopsBeforeAnyUpstreamSendAndStillCountsTheAttempt()
    {
        await using var proxy = await ProviderProxy.StartAsync(1, "sample", "marker", default, fence: () => false, observe: true);

        using var client = Transport.Client(proxy.Port);

        using var content = new StringContent("""{"model":"sample","messages":[{"role":"tool","content":"marker"}]}""");

        using var result = await client.PostAsync("/v1/chat/completions", content);

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);

        var attempt = Assert.Single(proxy.Sends)!;

        Assert.True(attempt["rejected"]!.GetValue<bool>());

        Assert.False(attempt["forwarded"]!.GetValue<bool>());

        Assert.True(attempt["markerPresent"]!.GetValue<bool>());

        Assert.Equal(1, attempt["priorToolResults"]!.GetValue<int>());
    }

    private static string Chunk(string id, string name, string fragment) => new JsonObject
    {
        ["model"] = "sample",
        ["choices"] = new JsonArray(new JsonObject
        {
            ["index"] = 0,
            ["delta"] = new JsonObject
            {
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0,
                    ["id"] = id,
                    ["function"] = new JsonObject { ["name"] = name, ["arguments"] = fragment }
                })
            }
        })
    }.ToJsonString();
}
