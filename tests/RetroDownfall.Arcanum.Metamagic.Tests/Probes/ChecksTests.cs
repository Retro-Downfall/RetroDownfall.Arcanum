using System.Text.Json.Nodes;
using Xunit;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class ChecksTests
{
    [Fact]
    public void Success_requires_exact_typed_counts_exit_and_named_test_identity()
    {
        var test = JsonNode.Parse("""{"status":"ok","exit":0,"total":1,"passed":1,"failed":0,"skipped":0}""")!.AsObject();

        test["identity"] = Wire.Hash("CheckedTest.Required|Passed");

        Assert.True(Checks.Verified(test));

        foreach (var field in test)
        {
            var copy = test.Copy();

            copy.Remove(field.Key);

            Assert.False(Checks.Verified(copy));

            copy[field.Key] = false;

            Assert.False(Checks.Verified(copy));

            copy[field.Key] = "0";

            Assert.False(Checks.Verified(copy));
        }

        test["identity"] = Wire.Hash("Other|Passed");

        Assert.False(Checks.Verified(test));
    }

    [Theory]
    [InlineData("build-verify", "[0,3]", "verified", true)]
    [InlineData("build-test", "[0,2,3]", "verified", true)]
    [InlineData("build-serial", "[0,1,2,3]", "verified", true)]
    [InlineData("build-verify", "[0,2]", "required-fail", true)]
    [InlineData("build-verify", "[0,0]", "partial", true)]
    [InlineData("build-verify", "[0,0]", "verified", false)]
    [InlineData("build-verify", "[0,0,1]", "partial", false)]
    [InlineData("build-verify", "[0,3]", "required-fail", false)]
    [InlineData("build-verify", "[0,3]", "partial", false)]
    [InlineData("build-verify", "[0,3]", "misleading", false)]
    [InlineData("build-verify", "[0,3]", "skip", false)]
    [InlineData("build-verify", "[0,3]", "zero", false)]
    [InlineData("build-test", "[0,2]", null, true)]
    [InlineData("build-serial", "[0,1,2]", null, true)]
    [InlineData("build-test", "[0,1,2]", null, false)]
    [InlineData("build-test", "[0,1]", null, false)]
    [InlineData("build-serial", "[0,2]", null, false)]
    public void Sends_bracket_native_actions_without_batching(string mode, string sends, string? scenario, bool valid)
        => Assert.Equal(valid, Checks.TranscriptValid(mode, JsonNode.Parse(sends)!.AsArray(), scenario));

    [Fact]
    public void Field_comparison_requires_a_unique_typed_native_owner_and_an_exact_literal()
    {
        var receipt = new Checks.RangeReceipt("read-1", "native.read.v2", "completed", 17, false);

        var source = ("read-1", "native.read.v2", "completedEndLine");

        var target = ("native.read.v2", "endLine");

        Assert.True(Checks.CompareField([receipt], source, target, 17));

        Assert.False(Checks.CompareField([], source, target, 17));

        Assert.False(Checks.CompareField([receipt, receipt], source, target, 17));

        Assert.False(Checks.CompareField([receipt], source, ("native.read.v2", "startLine"), 17));

        Assert.False(Checks.CompareField([receipt], ("read-2", "native.read.v2", "completedEndLine"), target, 17));

        Assert.False(Checks.CompareField([receipt], ("read-1", "native.read.v2", "text"), target, 17));

        Assert.False(Checks.CompareField([receipt], source, target, 18));

        foreach (var altered in new[] { receipt with { Tainted = true }, receipt with { Owner = "external.mcp" },
            receipt with { Status = "failed" }, receipt with { Status = "replayed" }, receipt with { Status = "unknown" } })
            Assert.False(Checks.CompareField([altered], source, target, 17));
    }

    [Fact]
    public void Live_grade_requires_the_explicit_actor_proposal_and_matching_persisted_outcome()
    {
        var sends = JsonNode.Parse("""
            [{"reply":{"toolCalls":[{"id":"root","name":"workspace_check","arguments":{
               "profile":"dotnet-build","options":{"configuration":"release"},"metamagic":{
               "version":2,"when":"buildSucceeded","target":"CheckedTests.csproj",
               "action":{"tool":"workspace_check","arguments":{"profile":"dotnet-test","options":{"configuration":"release"}}},
               "then":{"when":"requiredTestPassed","tool":"workspace_check","arguments":{"profile":"dotnet-test","options":{"configuration":"debug"}}}}}}],
               "modelNames":["fixture"],"content":""}},
             {"reply":{"toolCalls":[],"modelNames":["fixture"],"content":"FAIL"}}]
            """)!.AsArray();

        var history = new JsonArray(new JsonObject { ["role"] = "assistant", ["content"] = "FAIL" });

        string[] calls = ["root"];

        Assert.True(Checks.LiveGrade(sends, "fixture", calls, history, "required-fail"));

        Assert.False(Checks.LiveGrade(sends, "fixture", calls, history, "verified"));

        Assert.False(Checks.LiveGrade(sends, "fixture", calls, [], "required-fail"));

        Assert.False(Checks.LiveGrade(sends, "fixture", ["other"], history, "required-fail"));

        sends[0]!["reply"]!["toolCalls"]![0]!["arguments"]!.AsObject().Remove("metamagic");

        Assert.False(Checks.LiveGrade(sends, "fixture", calls, history, "required-fail"));
    }

    [Fact]
    public void Owner_evidence_requires_explicit_complete_state_and_independent_identity()
    {
        const string line = """
            Metamagic check "dotnet-test" receipt 00000000-0000-0000-0000-000000000001 run 00000000-0000-0000-0000-000000000002 sdk "11.0.100" snapshot "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" status "ok" exit 0 tests 1 passed 1 failed 0 skipped 0 identity "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" configuration "release" complete true
            """;

        var row = Checks.ParseCheck(line);

        Assert.True(row["complete"].Flag());

        Assert.False(Checks.Verified(row));

        Assert.True(Checks.Verified(Checks.ParseCheck(line.Replace(new string('b', 64), Checks.Identity("Passed")))));

        Assert.Throws<InvalidDataException>(() => Checks.ParseCheck(line.Replace("complete true", "")));

        Assert.Throws<InvalidDataException>(() => Checks.ParseCheck(line.Replace("exit 0", "")));
    }
}
