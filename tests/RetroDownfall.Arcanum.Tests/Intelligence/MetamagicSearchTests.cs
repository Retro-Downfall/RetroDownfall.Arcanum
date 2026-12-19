using System.Text.Json;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class MetamagicSearchTests
{
    [Fact]
    public void Search_menu_is_closed_under_Core_compilation()
    {
        string path = Path.Combine(TestRepositoryPaths.RepositoryRoot(),
            "tests/RetroDownfall.Arcanum.Tests/TestData/Contracts/Metamagic.Search.v1.json");

        using var json = JsonDocument.Parse(File.ReadAllBytes(path));

        var graphs = json.RootElement.GetProperty("graphs");

        var options = json.RootElement.GetProperty("options");

        Assert.Equal(4, graphs.GetPropertyCount());

        Assert.Equal(3, options.GetPropertyCount());

        foreach (var (mode, expected) in new[]
        {
            ("baseline", MetamagicHarness.Baseline),
            ("context", MetamagicHarness.Context),
            ("guarded", MetamagicHarness.Guarded),
            ("combined", MetamagicHarness.Combined),
        })
        {
            Assert.Equal(expected.Encode(), graphs.GetProperty(mode).GetRawText());

            if (mode == "combined") continue;

            var proposals = options.GetProperty(mode);

            Assert.Equal(mode == "baseline" ? 4 : 1, proposals.GetPropertyCount());

            foreach (var proposal in proposals.EnumerateObject())
            {
                string wire = proposal.Value.GetRawText();

                var patch = MetamagicPatch.Decode(wire).Value;

                Assert.Equal(wire, patch.Encode());

                var result = expected.Apply(patch);

                if (proposal.Name == "redirect")
                {
                    // A naked redirect has no reachable guard and must never be dispatched.
                    Assert.Equal("baseline", mode);

                    Assert.NotNull(Assert.Single(patch.Operations).AfterEdge);

                    Assert.True(result.IsFailure);

                    continue;
                }

                Assert.NotEqual(mode, proposal.Name);

                Assert.Equal(graphs.GetProperty(proposal.Name).GetRawText(), result.Value.Encode());
            }
        }
    }
}
