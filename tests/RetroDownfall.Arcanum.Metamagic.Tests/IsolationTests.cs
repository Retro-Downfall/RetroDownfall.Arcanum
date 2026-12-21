using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class IsolationTests
{
    [Fact]
    public void Model_lease_requires_one_exact_local_tag_and_digest()
    {
        const string model = "test:latest";

        var digest = Wire.Hash("weights");

        var tag = new JsonObject { ["name"] = model, ["digest"] = digest };

        var tags = new JsonArray(tag);

        Assert.Equal((model, digest), Ollama.Pin(tags, "TEST:latest", digest));

        Assert.Throws<InvalidDataException>(() => Ollama.Pin(tags, model, Wire.Hash("substituted")));

        tags.Add(tag.Copy());

        Assert.Throws<InvalidDataException>(() => Ollama.Pin(tags, model, digest));
    }

    [Fact]
    public void Unavailable_cost_and_duplicate_fields_cannot_create_a_proposal()
    {
        Assert.Throws<InvalidDataException>(() => new CliOptions("--state", "one", "--state", "two"));

        Assert.Throws<System.Text.Json.JsonException>(() => Wire.Parse("""{"a":1,"a":2}"""));
    }
}
