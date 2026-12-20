using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Api.Intelligence;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class MetamagicObservationTests
{
    [Theory]
    [InlineData("stop")]
    [InlineData("steer")]
    [InlineData("replace")]
    [InlineData("settle")]
    public async Task The_tool_worker_checks_the_captured_dispatch_even_with_an_unrelated_ambient_attempt(string transition)
    {
        var registry = new InferenceWorkRegistry(TimeProvider.System, NullLogger<InferenceWorkRegistry>.Instance);

        PingRequest request = new("inspect");

        var work = registry.Begin(request);

        work.MarkRunning(request);

        await using var attempt = work.BeginAttempt(null, work.StopToken);

        await using var other = registry.Begin(request).BeginAttempt(null, default);

        using var unrelated = other.Enter();

        Assert.False(work.OwnsToolEffect(attempt));

        using var effect = attempt.BeginToolEffect();

        Assert.True(work.OwnsToolEffect(attempt));

        Assert.False(work.OwnsToolEffect(other));

        await using var replacement = transition == "replace" ? work.BeginAttempt(null, default) : null;

        if (transition == "steer") attempt.RequestSteering();

        if (transition == "stop") registry.Stop(work.Id);

        if (transition == "settle") work.EndAttempt(attempt);

        Assert.False(work.OwnsToolEffect(attempt));

        Assert.Same(other, InferenceWorkAttempt.Current);
    }

    [Theory]
    [InlineData("Testing", "1", "disposable", null, true)]
    [InlineData("Production", "1", "disposable", null, false)]
    [InlineData("Testing", null, "disposable", null, false)]
    [InlineData("Testing", "1", null, null, false)]
    [InlineData("Testing", "1", "disposable", "guarded", false)]
    public void Only_the_isolated_operator_can_observe_the_ordinary_tool_binding(
        string environment, string? memory, string? verifier, string? mode, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ASPNETCORE_ENVIRONMENT"] = environment,
            ["ARCANUM_TEST_IN_MEMORY_CREDENTIALS"] = memory,
            ["ARCANUM_METAMAGIC_GRADER_PUBLIC_KEY"] = verifier,
            ["ARCANUM_METAMAGIC_QUALIFICATION"] = mode,
        }).Build();

        Assert.Equal(expected, MetamagicSelection.ObserveOrdinaryTools(configuration));

        Assert.False(MetamagicSelection.ObserveOrdinaryTools(null));
    }
}
