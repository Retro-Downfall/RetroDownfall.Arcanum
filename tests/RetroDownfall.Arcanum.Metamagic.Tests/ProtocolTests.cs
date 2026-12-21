using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void Locked_partitions_detect_reuse_and_require_independent_family_counts()
    {
        var rules = Wire.Contract("Metamagic.Evaluation.v2.json");

        var env = new JsonObject();

        foreach (string key in MeasurementProtocol.Bindings) env[key] = Wire.Hash(key);

        var members = new JsonArray();

        foreach (string split in rules["splits"]!.AsArray().Select(Wire.Text))
        {
            foreach (string stratum in rules["strata"]!.AsArray().Select(Wire.Text))
            {
                var row = new JsonObject { ["split"] = split, ["stratum"] = stratum };

                foreach (string key in MeasurementProtocol.Fields) row[key] = Wire.Hash(split + stratum + key);

                members.Add(row);
            }
        }

        var locked = MeasurementProtocol.Freeze(members, env);

        string pin = MeasurementProtocol.Digest(locked);

        Assert.True(JsonNode.DeepEquals(locked, MeasurementProtocol.Verify(locked, pin)));

        Assert.False(locked["meetsFamilyFloor"].Flag());

        Assert.DoesNotContain(members[0]!["id"].Text(), Wire.Compact(locked));

        locked["meetsFamilyFloor"] = true;

        Assert.Throws<InvalidDataException>(() => MeasurementProtocol.Verify(locked, MeasurementProtocol.Digest(locked)));

        foreach (string key in MeasurementProtocol.Fields)
        {
            var altered = members.DeepClone().AsArray();

            altered[^1]![key] = members[0]![key].Text();

            Assert.Throws<InvalidDataException>(() => MeasurementProtocol.Freeze(altered, env));
        }

        var alias = members[^1]!.AsObject().Copy();

        alias["id"] = Wire.Hash("another");

        members.Add(alias);

        var final = MeasurementProtocol.Freeze(members, env)["counts"]!["final"]!;

        Assert.Equal(7, final["families"].Number());

        Assert.Equal(8, final["tasks"].Number());

        alias["family"] = Wire.Hash("invented");

        Assert.Throws<InvalidDataException>(() => MeasurementProtocol.Freeze(members, env));

        members.RemoveAt(members.Count - 1);

        members.RemoveAt(members.Count - 1);

        Assert.Throws<InvalidDataException>(() => MeasurementProtocol.Freeze(members, env));
    }

    [Fact]
    public void Historical_count_has_no_authority()
    {
        var report = Wire.Parse("""{"contract":"metamagic-guarded-read-v1","pairs":[[{"mode":"guarded","sends":[{},{},{"rejected":true}],"certifiedOmissions":1}]]}""");

        Assert.Equal(2, MeasurementProtocol.ReadV1(report)[0]!["physicalAttempts"].Number());

        Assert.Throws<InvalidDataException>(() => MeasurementProtocol.Verify(report, MeasurementProtocol.Digest(report)));

        report["pairs"]![0]![0]!["certifiedOmissions"] = 2;

        Assert.Throws<InvalidDataException>(() => MeasurementProtocol.ReadV1(report));
    }
}
