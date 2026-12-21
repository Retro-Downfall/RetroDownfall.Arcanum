using System.Text.Json.Nodes;
using RetroDownfall.Arcanum.Metamagic;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class CompatibilityTests
{
    [Fact]
    public void Canonical_bytes_retain_the_existing_evidence_protocol()
    {
        var input = JsonNode.Parse("""{"z":1.0,"a":[1e-05,1.25,"🧙<>&'\n",true,null]}""");

        Assert.Equal("""{"a":[1e-05,1.25,"\ud83e\uddd9<>&'\n",true,null],"z":1.0}""", Wire.Canonical(input));

        Assert.Equal("e4c88e6d206835dbdd9fdc90cae12737808422d750b98ec130e4aa69a8fae86b",
            Wire.Digest(Wire.Contract("Metamagic.Evaluation.v1.json")));
    }
}
