using System.Text;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using static RetroDownfall.Arcanum.Metamagic.Tests.EvaluationTests;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class FinalTests
{
    [Fact]
    public void Independent_process_results_require_every_expected_test_and_no_skips()
    {
        var fixture = Parse("""{"kind":"process","workspace":"w","required":["one","two"],"exit":0}""");

        var facts = Parse("""{"kind":"process","workspace":"w","run":"r","assignment":"a","grader":"g","exit":0,"skipped":0,"failed":0,"completed":true,"complete":true,"independent":true,"passed":["one","two"]}""");

        Assert.True(Final.Grade(fixture, facts, "r", "a", "g"));

        foreach (string field in facts.Select(p => p.Key))
        {
            var changed = facts.Copy();

            changed.Remove(field);

            Assert.False(Final.Grade(fixture, changed, "r", "a", "g"));
        }

        facts["skipped"] = 1;

        Assert.False(Final.Grade(fixture, facts, "r", "a", "g"));
    }

    [Fact]
    public void Independent_receipts_bind_ordered_reads_without_disclosing_answers()
    {
        var plan = Plan();

        plan["split"] = "final";

        var rows = Observations(plan);

        var task = plan["tasks"]![0]!;

        var expected = new JsonObject
        {
            ["kind"] = "read", ["workspace"] = task["workspace"].Text(), ["marker"] = "private",
            ["reads"] = new JsonArray("first", "second"),
        };

        var checks = new JsonObject { [task["id"].Text()] = expected };

        var facts = new JsonArray();

        foreach (var row in rows.OfType<JsonObject>())
        {
            var observation = expected.Copy();

            observation["assignment"] = row["id"].Text();

            observation["run"] = row["run"].Text();

            observation["grader"] = plan["environment"]!["grader"].Text();

            row["callbackEvidence"] = row["guard"].Text() == "hit" ? new JsonArray(Digest(row["id"])) : new JsonArray();

            observation["callbackEvidence"] = row["callbackEvidence"]!.DeepClone();

            facts.Add((JsonNode)observation);
        }

        JsonObject Score() => Final.Score(plan, Digest(plan), rows, Controls(), checks, facts, null, null);

        var success = Score();

        Assert.Equal("inconclusive", success["decision"].Text());

        Assert.Equal("verified", success["evidence"]![0]!["outcome"].Text());

        Assert.DoesNotContain("private", Compact(success));

        facts[0]!["reads"] = new JsonArray("second", "first");

        var changed = Score();

        Assert.Equal("failed", changed["evidence"]![0]!["outcome"].Text());

        Assert.NotEqual(success["evidenceRoot"].Text(), changed["evidenceRoot"].Text());

        var hits = Enumerable.Range(0, rows.Count).Where(i => rows[i]!["guard"].Text() == "hit").ToArray();

        rows[hits[1]]!["callbackEvidence"] = rows[hits[0]]!["callbackEvidence"]!.DeepClone();

        Assert.Throws<InvalidDataException>(() => Score());

        facts[hits[1]]!["callbackEvidence"] = rows[hits[1]]!["callbackEvidence"]!.DeepClone();

        Assert.Throws<InvalidDataException>(() => Score());
    }

    [Fact]
    public void Signed_stages_bind_the_attachment_and_fence_before_publication()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var seen = new List<string>();

        bool current = true;

        byte[] Sign(byte[] bytes) => key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        void Publish(JsonObject envelope)
        {
            var bytes = Convert.FromBase64String(envelope["payload"].Text());

            Assert.True(key.VerifyData(bytes, Convert.FromBase64String(envelope["signature"].Text()),
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

            var payload = Parse(Encoding.UTF8.GetString(bytes));

            seen.Add(payload["stage"].Text());

            if (envelope["evidence"] is not null)
            {
                Assert.Equal(Hash("proof"), payload["measurement"]!["evidence"].Text());
            }
        }

        var owner = new Publication(new(), () => current, Sign, Publish);

        owner.Begin();

        owner.Complete(new(), "proof"u8.ToArray());

        Assert.Equal(["reserve", "expose", "complete"], seen);

        current = false;

        Assert.Throws<InvalidDataException>(() => owner.Begin());

        Assert.Equal(3, seen.Count);
    }
}
