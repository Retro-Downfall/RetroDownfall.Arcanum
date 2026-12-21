using System.Text.Json.Nodes;
using Xunit;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class ReadCaseTests
{
    private static JsonObject TaskKey(string kind, int variant = 0) =>
        new() { ["kind"] = kind, ["variant"] = variant, ["id"] = new string('a', 64) };

    [Fact]
    public void Examples_hide_private_targets_and_never_teach_the_plan()
    {
        foreach (int variant in Enumerable.Range(0, 14))
        {
            foreach (string kind in new[] { "known", "dependent", "single", "judgment", "changed", "failed" })
            {
                var sample = ReadCase.Create(TaskKey(kind, variant));

                Assert.Equal(sample.Prompt, ReadCase.Create(TaskKey(kind, variant)).Prompt);

                Assert.DoesNotMatch(@"(?i)metamagic|read_file|schema|tool call|proposal|plan|[{}]", sample.Prompt);

                Assert.Contains(sample.Paths[0], sample.Prompt);

                if (kind != "failed") Assert.DoesNotContain(sample.Answer, sample.Prompt);

                if (kind == "dependent")
                {
                    Assert.DoesNotContain(sample.Paths[1], sample.Prompt);

                    Assert.Contains(sample.Paths[1], sample.Files[sample.Paths[0]]);
                }

                if (kind is "known" or "changed" or "failed")
                {
                    Assert.Equal(4, sample.Prompt.Count(c => c == (char)96));

                    Assert.Contains("If ", sample.Prompt);

                    Assert.Equal(kind != "failed", sample.Files.ContainsKey(sample.Paths[0]));
                }

                if (kind is "single" or "judgment" or "failed") Assert.Single(sample.Paths);
            }

            var known = ReadCase.Create(TaskKey("known", variant));

            var changed = ReadCase.Create(TaskKey("changed", variant));

            Assert.NotEqual(known.Paths[1], changed.Paths[1]);

            Assert.DoesNotContain(changed.Answer, changed.Files[known.Paths[1]]);
        }
    }

    [Fact]
    public void Only_closed_keys_can_construct_examples()
    {
        var injected = TaskKey("known");

        injected["answer"] = "secret";

        var invalid = TaskKey("single");

        invalid["variant"] = false;

        foreach (var key in new[] { injected, invalid, TaskKey("text"), TaskKey("known", 14) })
            Assert.Throws<InvalidDataException>(() => ReadCase.Create(key));
    }

    [Theory]
    [InlineData("known", true)]
    [InlineData("changed", true)]
    [InlineData("dependent", false)]
    [InlineData("failed", true)]
    public void Only_the_exact_declared_target_can_be_proposed(string kind, bool allowed)
    {
        var sample = ReadCase.Create(TaskKey(kind));

        var args = new JsonObject { ["relativePath"] = sample.Paths[0] };

        var call = new JsonObject { ["name"] = "read_file", ["arguments"] = args };

        var item = new JsonObject
        {
            ["priorToolResults"] = 0, ["offered"] = true,
            ["reply"] = new JsonObject { ["toolCalls"] = new JsonArray(call) },
        };

        Assert.True(sample.Allows(item));

        var target = new JsonObject { ["relativePath"] = sample.Target };

        args["metamagic"] = new JsonObject
        {
            ["action"] = new JsonObject { ["tool"] = "read_file", ["arguments"] = target },
        };

        Assert.Equal(allowed, sample.Allows(item));

        item["offered"] = false;

        Assert.False(sample.Allows(item));

        item["offered"] = true;

        target["relativePath"] = "stale";

        Assert.False(sample.Allows(item));

        args.Remove("metamagic");

        call["name"] = "edit_file";

        Assert.False(sample.Allows(item));

        call["name"] = "read_file";

        item["priorToolResults"] = 1;

        Assert.False(sample.Allows(item));
    }
}
