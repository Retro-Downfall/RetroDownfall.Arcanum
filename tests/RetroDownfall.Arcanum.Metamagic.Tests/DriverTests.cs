using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class DriverTests
{
    [Theory]
    [InlineData("""{"choice":"combined"}""", true)]
    [InlineData("""{"choice":"redirect"}""", false)]
    [InlineData("""{"choice":"guarded","choice":"guarded"}""", false)]
    [InlineData("""{"choice":"guarded","comment":"unexpected"}""", false)]
    [InlineData("""{"choice":"abstain"}""", false)]
    public void Proposer_is_closed_and_charges_rejected_choices(string reply, bool valid)
    {
        var menu = Search.Menu("baseline", []);

        var request = Live.ProposerTurn("test:local", menu);

        Assert.DoesNotContain("redirect", request["statelessMessages"]![1]!["content"].Text());

        Assert.True(request["disableMcpTools"].Flag());

        var send = Wire.Parse("""{"status":200,"usage":{"total_tokens":79},"rejected":false,"unreadable":false,"refused":false,"reply_calls":[]}""");

        var proposal = Live.Decode(reply, new JsonArray(send), menu);

        Assert.Equal(79, proposal["tokens"].Number());

        Assert.Equal(valid ? 1 : 0, proposal["choices"]!.AsArray().Count);

        Assert.Equal(!valid && !reply.Contains("abstain"), proposal.ContainsKey("invalid"));
    }

    [Fact]
    public void Conditional_authoring_is_scoped_to_literal_pairs_and_versioned_separately()
    {
        var choices = Live.ProposeEdits(new() { ["generation"] = 1 })["choices"]!.AsArray();

        Assert.Contains(choices, choice => JsonNode.DeepEquals(choice,
            new JsonArray("plan:guarded", "scope:knownPair", "prompt:precise")));

        var offered = Manifest.Extend(null, "plan:guarded", "scope:knownPair", "prompt:precise");

        var firstOnly = Manifest.Extend(null, "plan:guarded", "scope:knownPair", "prompt:conditional");

        Assert.NotEqual(Manifest.Revision(firstOnly), Manifest.Revision(offered));

        var control = Manifest.Extend(offered, "plan:retained");

        Assert.NotEqual(Manifest.Revision(control), Manifest.Revision(offered));

        Assert.Throws<InvalidDataException>(() => Manifest.Extend(offered, "scope:always"));

        Assert.Throws<InvalidDataException>(() => Manifest.Extend(offered, "plan:chain"));

        Assert.Throws<InvalidDataException>(() => Manifest.Extend(null, "plan:guarded", "prompt:precise"));

        var feedback = new JsonObject
        {
            ["revision"] = Manifest.Revision(offered), ["misses"] = 0, ["repeated"] = 1,
        };

        var edits = Live.ProposeEdits(new()
        {
            ["generation"] = 2, ["manifest"] = offered, ["parent"] = Manifest.Revision(offered),
            ["feedback"] = new JsonArray(feedback),
        });

        Assert.True(JsonNode.DeepEquals(new JsonArray(new JsonArray("plan:retained")), edits["choices"]));
    }

    [Fact]
    public void Feedback_must_belong_to_the_current_revision()
    {
        var request = Wire.Parse("""{"parent":"a","generation":2,"feedback":[{"revision":"b","misses":1,"repeated":0}]}""");

        Assert.Empty(Live.ProposeEdits(request)["choices"]!.AsArray());

        request["parent"] = "b";

        Assert.Equal(2, Live.ProposeEdits(request)["choices"]!.AsArray().Count);
    }
}
