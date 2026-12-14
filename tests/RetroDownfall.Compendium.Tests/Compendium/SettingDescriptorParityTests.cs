using System.Reflection;
using RetroDownfall.Compendium.Ux.ViewModels;
using RetroDownfall.Arcanum.Core.Logging;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Compendium.Ux.Models;
using Xunit;

namespace RetroDownfall.Compendium.Ux.Tests.Compendium;

public sealed class SettingDescriptorParityTests
{
    [Theory]
    [InlineData("providers.models.reasoning.maxBudgetTokens")]
    [InlineData("providers.guildUsageReconciliation")]
    [InlineData("cost.budget.enabled")]
    [InlineData("cost.budget.dailyLimitUsd")]
    [InlineData("integrations.a2A.inboundPeers.grant.budget.usd.mode")]
    [InlineData("integrations.a2A.inboundPeers.grant.budget.usd.value")]
    [InlineData("integrations.a2A.inboundPeers.grant.budget.tokens.mode")]
    [InlineData("integrations.a2A.inboundPeers.grant.budget.tokens.value")]
    public void Retired_budget_authority_has_no_editable_setting(string key)
    {
        Assert.Null(SettingDescriptors.Find(key));
    }

    [Fact]
    public void Buffered_logging_editor_explains_the_host_floor_and_offers_only_effective_levels()
    {
        SettingDescriptor descriptor = SettingDescriptors.All.Single(value => value.Key == "host.minLogLevelInBuffer");

        GenericSettingFieldViewModel field = new(descriptor, LogLevel.Information);

        Assert.DoesNotContain(LogLevel.Debug, field.EnumValues);

        Assert.DoesNotContain(LogLevel.Trace, field.EnumValues);

        Assert.Contains("Information", descriptor.Description, StringComparison.Ordinal);

        Assert.Equal("Buffered log level", descriptor.Label);
    }

    [Fact]

    public void Every_numeric_descriptor_clamp_matches_ArcanumSettingClamps_bounds()
    {
        TypeInfo clamps = typeof(ArcanumSettingClamps).GetTypeInfo();

        List<(SettingDescriptor Descriptor, string Reason)> failures = [];

        foreach (SettingDescriptor descriptor in SettingDescriptors.All)

        {
            if (string.IsNullOrEmpty(descriptor.ClampName))

            {
                continue;
            }

            MethodInfo? method = clamps.GetMethod(
                descriptor.ClampName,
                BindingFlags.Public | BindingFlags.Static);

            if (method is null)

            {
                failures.Add((descriptor, $"No ArcanumSettingClamps.{descriptor.ClampName} method found."));

                continue;
            }

            ParameterInfo[] parameters = method.GetParameters();

            if (parameters.Length != 1)

            {
                failures.Add((descriptor, $"{descriptor.ClampName} has an unsupported parameter contract."));

                continue;
            }

            Type paramType = parameters[0].ParameterType;

            object minInput = GetMinValue(paramType);

            object maxInput = GetMaxValue(paramType);

            object clampedMin = method.Invoke(
                null,
                [minInput])!;

            object clampedMax = method.Invoke(
                null,
                [maxInput])!;

            decimal actualMin = Convert.ToDecimal(clampedMin, System.Globalization.CultureInfo.InvariantCulture);

            decimal actualMax = Convert.ToDecimal(clampedMax, System.Globalization.CultureInfo.InvariantCulture);

            if (actualMin != descriptor.Min)

            {
                failures.Add((descriptor, $"Min mismatch for {descriptor.Key}: descriptor={descriptor.Min}, clamp={actualMin}."));
            }

            if (actualMax != descriptor.Max)

            {
                failures.Add((descriptor, $"Max mismatch for {descriptor.Key}: descriptor={descriptor.Max}, clamp={actualMax}."));
            }
        }

        if (failures.Count > 0)

        {
            string report = string.Join("\n", failures.Select(f => $"  {f.Descriptor.Key}: {f.Reason}"));

            Assert.Fail($"{failures.Count} descriptor/clamp mismatch(es):\n{report}");
        }
    }

    [Fact]

    public void Every_editable_numeric_control_has_a_clamp_name()
    {
        SettingKind[] numericKinds = [SettingKind.Int, SettingKind.Long, SettingKind.Float];

        List<string> missing = SettingDescriptors.All

            .Where(d => numericKinds.Contains(d.Kind)
                && GenericSettingsUpdater.ResolveCollectionTemplatePath(d.Key) is null
                && string.IsNullOrEmpty(d.ClampName))

            .Select(d => d.Key)

            .ToList();

        Assert.True(missing.Count == 0, $"Numeric descriptors missing ClampName: {string.Join(", ", missing)}");
    }

    [Theory]
    [InlineData("providers.models.reasoning.wireDialect", typeof(ReasoningWireDialect))]
    [InlineData("providers.outputTokenLimitWireDialect", typeof(OutputTokenLimitWireDialect))]
    public void Reasoning_enum_descriptors_match_contract_types(string key, Type enumType)
    {
        SettingDescriptor descriptor = Assert.Single(SettingDescriptors.All, d => d.Key == key);

        Assert.Equal(SettingKind.Enum, descriptor.Kind);
        Assert.Equal(enumType, descriptor.EnumType);
    }

    [Fact]
    public void Provider_reasoning_replay_descriptor_is_a_boolean()
    {
        SettingDescriptor descriptor = Assert.Single(SettingDescriptors.All,
            static d => d.Key == "providers.replayReasoningContent");

        Assert.Equal(ConfigSection.Providers, descriptor.Section);
        Assert.Equal(SettingKind.Bool, descriptor.Kind);
        Assert.False(descriptor.AllowUnset);
    }

    [Fact]
    public void Pricing_reasoning_descriptor_uses_output_price_bounds()
    {
        SettingDescriptor descriptor = Assert.Single(
            SettingDescriptors.All,
            static d => d.Key == "cost.pricing.defaultPricing.reasoningPer1M");

        Assert.Equal(SettingKind.Float, descriptor.Kind);
        Assert.Equal(0, descriptor.Min);
        Assert.Equal(1_000_000, descriptor.Max);
        Assert.Equal(nameof(ArcanumSettingClamps.PricingOutputPer1M), descriptor.ClampName);
    }

    [Fact]

    public void Retention_rules_have_editable_enabled_and_days_fields_in_named_groups()
    {
        string[] ruleKeys =
        [
            "activeSessions",
            "archivedSessions",
            "entries",
            "attachments",
            "uploadedFiles",
            "completedBatches",
            "sagaMemories",
            "lexiconEntries",
            "campaignSummaries",
            "guildContent",
            "guildRecords",
            "workspaceIndexes",
            "sessionEntryEmbeddings",
            "auditLogs",
            "guardrailLogs",
            "idempotencyClaims",
            "accounting",
            "longRunningOperations",
            "sanctumBreaches",
            "daemonHistory",
        ];

        foreach (string ruleKey in ruleKeys)
        {
            SettingDescriptor enabled = Assert.Single(
                SettingDescriptors.All,
                candidate => candidate.Key == $"retention.{ruleKey}.enabled");

            SettingDescriptor days = Assert.Single(
                SettingDescriptors.All,
                candidate => candidate.Key == $"retention.{ruleKey}.days");

            Assert.Equal(ConfigSection.Retention, enabled.Section);

            Assert.Equal(SettingKind.Bool, enabled.Kind);

            Assert.False(string.IsNullOrWhiteSpace(enabled.Group));

            Assert.Equal(ConfigSection.Retention, days.Section);

            Assert.Equal(SettingKind.Int, days.Kind);

            Assert.Equal(1, days.Min);

            Assert.Equal(3_650, days.Max);

            Assert.Equal(nameof(ArcanumSettingClamps.RetentionRuleDays), days.ClampName);

            Assert.Equal(enabled.Group, days.Group);
        }
    }

    [Theory]
    [InlineData(
        "execution.maxConcurrentApprentices",
        1,
        50,
        nameof(ArcanumSettingClamps.MaxConcurrentApprentices))]
    [InlineData(
        "execution.maxSseConnections",
        1,
        100,
        nameof(ArcanumSettingClamps.MaxSseConnections))]
    [InlineData(
        "daemon.maxConcurrentJobs",
        1,
        1_024,
        nameof(ArcanumSettingClamps.DaemonMaxConcurrentJobs))]
    public void Capacity_descriptor_matches_contract_bounds(
        string key,
        int min,
        int max,
        string clampName)
    {
        SettingDescriptor descriptor = Assert.Single(SettingDescriptors.All, d => d.Key == key);

        Assert.Equal((decimal)min, descriptor.Min);
        Assert.Equal((decimal)max, descriptor.Max);
        Assert.Equal(clampName, descriptor.ClampName);
    }

    [Theory]
    [InlineData("security.guardrails.detectEmail")]
    [InlineData("security.guardrails.detectPhone")]
    [InlineData("security.guardrails.detectSsn")]
    [InlineData("security.guardrails.detectCreditCard")]
    public void Guardrail_detector_descriptors_expose_independent_boolean_policy(string key)
    {
        SettingDescriptor descriptor = Assert.Single(SettingDescriptors.All, value => value.Key == key);

        Assert.Equal(SettingKind.Bool, descriptor.Kind);

        Assert.Equal(ConfigSection.Security, descriptor.Section);

        Assert.Equal("Content filters", descriptor.Group);
    }

    private static object GetMinValue(Type type)
    {
        if (type == typeof(int))

        {
            return int.MinValue;
        }

        if (type == typeof(long))

        {
            return long.MinValue;
        }

        if (type == typeof(float))

        {
            return float.NegativeInfinity;
        }

        if (type == typeof(double))

        {
            return double.NegativeInfinity;
        }

        if (type == typeof(decimal))

        {
            return decimal.MinValue;
        }

        throw new NotSupportedException($"Unsupported clamp parameter type {type}");
    }

    private static object GetMaxValue(Type type)
    {
        if (type == typeof(int))

        {
            return int.MaxValue;
        }

        if (type == typeof(long))

        {
            return long.MaxValue;
        }

        if (type == typeof(float))

        {
            return float.PositiveInfinity;
        }

        if (type == typeof(double))

        {
            return double.PositiveInfinity;
        }

        if (type == typeof(decimal))

        {
            return decimal.MaxValue;
        }

        throw new NotSupportedException($"Unsupported clamp parameter type {type}");
    }
}
