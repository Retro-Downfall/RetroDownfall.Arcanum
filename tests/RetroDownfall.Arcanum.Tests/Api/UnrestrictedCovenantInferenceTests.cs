using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Api.Intelligence.Tools;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Covenant;
using RetroDownfall.Arcanum.Infrastructure.Data.Covenant;
using RetroDownfall.Arcanum.Tests.Support;

namespace RetroDownfall.Arcanum.Tests.Api;

[Collection("ProcessEnvironment")]
public sealed class UnrestrictedCovenantInferenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ordinary_turn_does_not_require_protected_persistence_or_maintenance_in_unrestricted_mode(bool savedMaintenance)
    {
        using HostProcessToolsEscapeHatchScope hatch = new();

        ArcanumSettings settings = new()
        {
            Features = new FeatureSettings
            {
                Covenant = true,
                AgentMemoryRecall = true,
                LongRest = savedMaintenance,
                CampaignRollups = savedMaintenance,
            },
        };

        using ServiceProvider services = new ServiceCollection()
            .AddSingleton<IOptionsMonitor<ArcanumSettings>>(new TestOptionsMonitor<ArcanumSettings>(settings))
            .BuildServiceProvider();

        DefaultHttpContext http = new() { RequestServices = services };

        PingRequest request = new("hello");

        CanonicalCampaignContext campaign = CanonicalCampaignContext.GlobalOnly;

        ArcanumInvocationContext normal = ArcanumInvocationContexts.ForTurn(http, request, campaign);

        Assert.True(CampaignRollupTurnPreparer.IsLiveEligible(settings, request, normal, requireProtectedToolPersistence: true));

        Assert.True(ArcanumMemoryRecallTool.IsEligible(request, normal, settings.Features.AgentMemoryRecall));

        PublishUnrestrictedStartup();

        ArcanumInvocationContext unrestricted = ArcanumInvocationContexts.ForTurn(http, request, campaign);

        Assert.False(CampaignRollupTurnPreparer.IsLiveEligible(settings, request, unrestricted, requireProtectedToolPersistence: true));

        Assert.Equal(ArcanumExecutionSurface.StatelessOperatorTurn, unrestricted.Surface);

        Assert.False(unrestricted.CanReadCovenant);

        Assert.False(ArcanumMemoryRecallTool.IsEligible(request, unrestricted, settings.Features.AgentMemoryRecall));

        Assert.True(settings.Features.Covenant);

        Assert.Equal(savedMaintenance, settings.Features.LongRest);
    }

    [Fact]
    public void Effective_availability_is_suspended_while_the_saved_feature_remains_enabled()
    {
        using HostProcessToolsEscapeHatchScope hatch = new();

        PublishUnrestrictedStartup();

        CovenantAvailability availability = new();

        ArcanumSettings settings = new() { Features = new FeatureSettings { Covenant = true } };

        using CovenantFeatureConfigurationPublisher publisher = new(
            availability, new TestOptionsMonitor<ArcanumSettings>(settings), NullLogger<CovenantFeatureConfigurationPublisher>.Instance);

        publisher.Start();

        Assert.False(availability.Current.FeatureEnabled);

        Assert.True(settings.Features.Covenant);
    }

    private static void PublishUnrestrictedStartup()
    {
        HostProcessToolsRuntimePolicy startup = new();

        Assert.True(startup.Publish(new HostProcessToolsStartupDecision(
            HostProcessToolsMarkerPairDisposition.Clean,
            CovenantPermitted: false,
            HostProcessToolsPermitted: false,
            UnrestrictedToolsPermitted: true)).IsSuccess);

        HostProcessToolPolicy.BindStartupDecision(startup);
    }
}
