using System.Text.Json.Nodes;
using Xunit;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class ParityTests
{
    private const string Ordinary = "492016efc1fd91c753677d7a68d45afdae05b6cbfffba9574a31d041f3fe2367";

    [Fact]
    public void Evaluation_reuses_the_immutable_six_arm_policy()
    {
        JsonObject policy = Evaluation.Policy();

        Assert.Equal(Ordinary, policy["graphs"]?["baseline"]?.GetValue<string>());

        Assert.Equal(1024, policy["families"]?.GetValue<int>());
    }

    [Fact]
    public void The_first_menu_binds_compiled_ordinary_and_exposes_only_reviewed_edits()
    {
        JsonObject request = Search.Menu("baseline", []);

        Assert.Equal(Ordinary, request["parent"]?.GetValue<string>());

        Assert.True(JsonNode.DeepEquals(new JsonArray("context", "guarded", "combined", "redirect"), request["choices"]));
    }

    [Fact]
    public void Uncoached_pilot_freezes_disjoint_membership_and_cannot_qualify()
    {
        JsonObject a = new() { ["id"] = new string('a', 64), ["kind"] = "known", ["variant"] = 0 };

        JsonObject b = new() { ["id"] = new string('b', 64), ["kind"] = "known", ["variant"] = 1 };

        JsonObject frozen = Generations.Freeze([a], [b], Ordinary);

        Assert.True(frozen["pilot"]?.GetValue<bool>());

        Assert.Equal("9", frozen["comparisons"]?.ToString());

        Assert.Throws<InvalidDataException>(() => Generations.Freeze([a.DeepClone()], [a.DeepClone()], Ordinary));
    }
}
