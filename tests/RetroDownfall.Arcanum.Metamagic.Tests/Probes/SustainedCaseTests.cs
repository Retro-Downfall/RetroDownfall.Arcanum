namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class SustainedCaseTests
{
    private static readonly string Seed = Wire.Hash("unseen");

    [Fact]
    public void A_correct_answer_after_only_the_first_read_is_a_failure()
    {
        var sample = SustainedCase.Create("dependencyChain", "original", Seed);

        string first = sample.Paths[0];

        Assert.False(sample.Grade([first], [sample.Files[first]], sample.Answer));
    }

    [Theory]
    [InlineData("longCoding", 4, false)]
    [InlineData("dependencyChain", 2, true)]
    [InlineData("contextHeavy", 2, true)]
    [InlineData("sparseReuse", 1, false)]
    [InlineData("novelJudgment", 2, false)]
    [InlineData("recovery", 1, true)]
    [InlineData("legalBatch", 3, false)]
    [InlineData("unsupported", 2, false)]
    public void Both_fixed_wordings_share_the_same_task_and_admission(string stratum, int count, bool eligible)
    {
        var original = SustainedCase.Create(stratum, "original", Seed);

        var paraphrase = SustainedCase.Create(stratum, "paraphrase", Seed);

        var independent = SustainedCase.Create(stratum, "original", Wire.Hash("another"));

        Assert.NotEqual(original.Prompt, paraphrase.Prompt);

        Assert.Equal(original.Answer, paraphrase.Answer);

        Assert.Equal(original.Files, paraphrase.Files);

        Assert.Equal(original.Paths, paraphrase.Paths);

        Assert.NotEqual(original.Files, independent.Files);

        foreach (var sample in new[] { original, paraphrase })
        {
            Assert.Equal(count, sample.Paths.Length);

            Assert.Equal(eligible, sample.KnownPair);

            Assert.Equal(stratum == "recovery", sample.Missing);

            Assert.DoesNotMatch(@"(?i)metamagic|read_file|proposal|plan|schema|tool call|[{}]", sample.Prompt);

            Assert.Contains(sample.Paths[0], sample.Prompt);

            if (!sample.Missing) Assert.DoesNotContain(sample.Answer, sample.Prompt);

            if (stratum is "novelJudgment" or "unsupported") Assert.DoesNotContain(sample.Paths[1], sample.Prompt);

            Assert.All(sample.Files.Values, source => Assert.DoesNotContain('\n', source));
        }
    }

    [Theory]
    [InlineData("longCoding")]
    [InlineData("dependencyChain")]
    [InlineData("contextHeavy")]
    [InlineData("sparseReuse")]
    [InlineData("novelJudgment")]
    [InlineData("legalBatch")]
    public void Only_legal_batch_can_reorder_complete_paired_observations(string stratum)
    {
        var sample = SustainedCase.Create(stratum, "original", Seed);

        var paths = sample.Paths;

        string[] values = [.. paths.Select(path => sample.Files[path])];

        Assert.True(sample.Grade(paths, values, sample.Answer));

        Assert.False(sample.Grade(paths, values, sample.Answer + "!"));

        Assert.False(sample.Grade(paths, [.. values, "extra"], sample.Answer));

        Assert.False(sample.Grade([.. paths, paths[0]], [.. values, values[0]], sample.Answer));

        Assert.False(sample.Grade(["unknown", .. paths[1..]], values, sample.Answer));

        Assert.False(sample.Grade(paths, ["forged", .. values[1..]], sample.Answer));

        if (paths.Length == 1) return;

        Assert.Equal(stratum == "legalBatch", sample.Grade([.. paths.Reverse()], [.. values.Reverse()], sample.Answer));

        Assert.False(sample.Grade([.. paths.Reverse()], values, sample.Answer));

        Assert.False(sample.Grade([paths[0], paths[0]], [values[0], values[0]], sample.Answer));
    }

    [Theory]
    [InlineData(0, 1, 2)]
    [InlineData(0, 2, 1)]
    [InlineData(1, 0, 2)]
    [InlineData(1, 2, 0)]
    [InlineData(2, 0, 1)]
    [InlineData(2, 1, 0)]
    public void Three_independent_reads_must_match_their_own_values_exactly_once(int first, int second, int third)
    {
        var sample = SustainedCase.Create("legalBatch", "original", Seed);

        Assert.Equal(3, sample.Paths.Length);

        string[] paths = [sample.Paths[first], sample.Paths[second], sample.Paths[third]];

        string[] values = [.. paths.Select(path => sample.Files[path])];

        Assert.True(sample.Grade(paths, values, sample.Answer));

        Assert.False(sample.Grade(paths, [values[0], values[2], values[1]], sample.Answer));

        paths[2] = paths[1];

        values[2] = values[1];

        Assert.False(sample.Grade(paths, values, sample.Answer));
    }

    [Fact]
    public void Long_coding_requires_derived_evidence_and_the_context_heavy_frame_has_a_large_first_result()
    {
        var code = SustainedCase.Create("longCoding", "original", Seed);

        Assert.All(code.Files.Values, source => Assert.DoesNotContain(code.Answer, source));

        var context = SustainedCase.Create("contextHeavy", "original", Seed);

        Assert.True(context.Files[context.Paths[0]].Length >= 4096);
    }

    [Fact]
    public void The_routing_table_does_not_reveal_the_route_answer_even_as_a_suffix()
    {
        var routing = SustainedCase.Create("contextHeavy", "original", Seed);

        Assert.DoesNotContain(routing.Answer[1..], routing.Files[routing.Paths[0]]);
    }

    [Theory]
    [InlineData("original")]
    [InlineData("paraphrase")]
    public void The_eligible_families_pose_distinct_questions(string variant)
    {
        var chain = SustainedCase.Create("dependencyChain", variant, Seed);

        var routing = SustainedCase.Create("contextHeavy", variant, Seed);

        var recovery = SustainedCase.Create("recovery", variant, Seed);

        Assert.Contains("Tag", chain.Prompt);

        Assert.Contains("Destination", routing.Prompt);

        Assert.Contains("rollback", recovery.Prompt, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("Destination", routing.Files[routing.Paths[1]]);

        Assert.DoesNotContain("Tag", routing.Prompt);

        Assert.DoesNotContain("Tag", recovery.Prompt);
    }

    [Fact]
    public void The_recovery_case_requires_an_exact_missing_receipt_and_no_second_read()
    {
        var sample = SustainedCase.Create("recovery", "original", Seed);

        Assert.False(sample.Files.ContainsKey(sample.Paths[0]));

        string withheld = Assert.Single(sample.Files.Keys);

        Assert.Contains(withheld, sample.Prompt);

        Assert.True(sample.Grade(sample.Paths, ["notFound"], "UNAVAILABLE"));

        Assert.False(sample.Grade(sample.Paths, ["accessDenied"], "UNAVAILABLE"));

        Assert.False(sample.Grade([.. sample.Paths, withheld], ["notFound", sample.Files[withheld]], "UNAVAILABLE"));
    }

    [Fact]
    public void Unsupported_sequence_requires_the_single_directory_entry_and_its_file()
    {
        var sample = SustainedCase.Create("unsupported", "original", Seed);

        string path = Assert.Single(sample.Files.Keys);

        Assert.Equal(["docs", path], sample.Paths);

        Assert.True(sample.Grade(sample.Paths, [path, sample.Files[path]], sample.Answer));

        Assert.False(sample.Grade(sample.Paths, [path + "\nextra", sample.Files[path]], sample.Answer));
    }

    [Fact]
    public void Only_the_frozen_input_vocabulary_is_accepted()
    {
        Assert.Throws<InvalidDataException>(() => SustainedCase.Create("extra", "original", Seed));

        Assert.Throws<InvalidDataException>(() => SustainedCase.Create("longCoding", "resample", Seed));

        Assert.Throws<InvalidDataException>(() => SustainedCase.Create("longCoding", "original", "../" + Seed[3..]));

        Assert.Throws<InvalidDataException>(() => SustainedCase.Create("longCoding", "original", Seed[1..]));
    }
}
