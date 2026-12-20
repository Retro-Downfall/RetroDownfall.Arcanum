namespace RetroDownfall.Arcanum.Metamagic.Tests;

public sealed class CommandTests
{
    [Theory]
    [InlineData("read")]
    [InlineData("chain")]
    [InlineData("selection")]
    [InlineData("search")]
    [InlineData("evaluate")]
    public async Task Missing_live_consent_precedes_any_host_or_model_lookup(string command)
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Program.RunAsync(command, new(), default));

        Assert.Equal("liveRequired", error.Message);
    }

    [Fact]
    public async Task Inspection_cannot_be_combined_with_a_live_run()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Program.RunAsync("search", new("--inspect", "--live", "--state", "missing"), default));
    }
}
