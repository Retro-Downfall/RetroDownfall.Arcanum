using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class ConditionalPrivacyTests
{
    private static readonly string Seed = Wire.Hash("private-conditional");

    private static JsonObject Message(string role, string text) => new() { ["role"] = role, ["content"] = text };

    [Theory]
    [InlineData("dependencyChain")]
    [InlineData("contextHeavy")]
    [InlineData("recovery")]
    [InlineData("novelJudgment")]
    [InlineData("unsupported")]
    public void Public_wordings_are_valid_but_declarations_cannot_supply_fixture_paths_or_answers(string stratum)
    {
        foreach (string variant in new[] { "original", "paraphrase" })
        {
            var fixture = SustainedCase.Create(stratum, variant, Seed);

            var probe = new SustainedProbe(new(Seed, stratum, variant, "ordinary", "conditionalCold", 0, fixture), () => true);

            var request = Wire.Parse("""
                {"messages":[],"max_tokens":1024,"reasoning_effort":"low","tools":[{"function":{
                  "name":"read_file","parameters":{"properties":{"relativePath":{"type":"string"}}}}}]}
                """);

            request["messages"]!.AsArray().Add(Message("user", fixture.Prompt));

            var declaration = request["tools"]![0]!["function"]!;

            Assert.True(probe.Observe(request, "")["declarationMatched"].Yes());

            declaration["description"] = "Read " + fixture.Files.Keys.Last();

            Assert.False(probe.Observe(request, "")["declarationMatched"].Yes());

            declaration["description"] = "Read a file.";

            declaration["parameters"]!["properties"]!["relativePath"]!["default"] = fixture.Answer;

            Assert.False(probe.Observe(request, "")["declarationMatched"].Yes());
        }
    }

    [Theory]
    [InlineData("dependencyChain")]
    [InlineData("contextHeavy")]
    [InlineData("novelJudgment")]
    [InlineData("unsupported")]
    public void Answer_is_private_until_the_second_tool_result_even_in_replayed_history(string stratum)
    {
        var fixture = SustainedCase.Create(stratum, "original", Seed);

        JsonArray messages = [Message("user", fixture.Prompt), Message("tool", "first"), Message("tool", fixture.Answer)];

        JsonObject request = new() { ["messages"] = messages };

        Assert.True(ConditionalEvidence.IsPrivate(fixture, request, new JsonObject()));

        messages[1]!["content"] = fixture.Answer;

        Assert.False(ConditionalEvidence.IsPrivate(fixture, request, new JsonObject()));

        messages.RemoveAt(2);

        messages.RemoveAt(1);

        messages.Add(Message("system", fixture.Answer));

        Assert.False(ConditionalEvidence.IsPrivate(fixture, request, new JsonObject()));
    }

    [Theory]
    [InlineData("novelJudgment")]
    [InlineData("unsupported")]
    public void Discovery_may_reveal_the_target_only_from_the_first_result_onward(string stratum)
    {
        var fixture = SustainedCase.Create(stratum, "original", Seed);

        string target = fixture.Paths[1];

        JsonArray messages = [Message("user", fixture.Prompt), Message("tool", target), Message("assistant", target)];

        JsonObject request = new() { ["messages"] = messages };

        Assert.True(ConditionalEvidence.IsPrivate(fixture, request, new JsonObject()));

        messages.Insert(0, Message("system", target));

        Assert.False(ConditionalEvidence.IsPrivate(fixture, request, new JsonObject()));
    }
}
