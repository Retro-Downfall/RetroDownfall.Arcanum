using Xunit;

namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class ReplayProbeTests
{
    [Fact]
    public void Positive_control_and_six_tampered_replays() => ReplayProbe.SelfTest();

    [Theory]
    [InlineData("")]
    [InlineData("incorrect")]
    public void Requires_a_nonempty_byte_identical_prefix(string prefix)
    {
        Assert.Throws<InvalidDataException>(() => ReplayProbe.Verify([0, 2], System.Text.Encoding.UTF8.GetBytes(prefix),
            "prefix-answer"u8.ToArray(), "prefix-answer"u8.ToArray(), ["a", "b"], ["a", "b"]));
    }

    [Fact]
    public void Distinct_receipts_cannot_change_order() =>
        Assert.Throws<InvalidDataException>(() => ReplayProbe.Verify([0, 2], [1], [1, 2], [1, 2], ["a", "b"], ["b", "a"]));
}
