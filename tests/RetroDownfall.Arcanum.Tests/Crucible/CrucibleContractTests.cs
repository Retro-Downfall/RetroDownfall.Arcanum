using System.Text.Json;
using RetroDownfall.Arcanum.Core.Crucible;
using RetroDownfall.Arcanum.Core.Serialization;

namespace RetroDownfall.Arcanum.Tests.Crucible;

public sealed class CrucibleContractTests
{
    private const string OutcomeJson = """
        {
          "outcomeId": "ef409d57-280e-45a8-9775-4071a5ef0ce0",
          "runId": "179c8934-69b9-439d-80ab-680271bcf399",
          "attemptId": "cb71b113-f18b-447b-b6e9-c19dc0decd84",
          "binding": {
            "target": "workspace:alpha",
            "candidateRevision": "candidate-a",
            "acceptanceRevision": "suite-b"
          },
          "verdict": "pass",
          "evidence": {
            "processState": "completed",
            "exitCode": 0,
            "outputState": "complete",
            "workspaceRevision": "candidate-a",
            "artifactRevision": "artifact-c",
            "harnessRevision": "harness-d",
            "environmentRevision": "environment-e"
          },
          "accounting": []
        }
        """;

    [Fact]
    public void Zero_model_verdict_round_trips_and_requires_the_same_target_candidate_and_acceptance()
    {
        CrucibleOutcome outcome = Read(OutcomeJson);

        Assert.True(outcome.IsPassFor(new("workspace:alpha", "candidate-a", "suite-b")));

        Assert.False(outcome.IsPassFor(new("workspace:beta", "candidate-a", "suite-b")));

        Assert.False(outcome.IsPassFor(new("workspace:alpha", "candidate-b", "suite-b")));

        Assert.False(outcome.IsPassFor(new("workspace:alpha", "candidate-a", "suite-c")));

        Assert.Empty(outcome.Accounting);

        string json = JsonSerializer.Serialize(outcome, CrucibleJsonContext.Default.CrucibleOutcome);

        using JsonDocument roundTrip = JsonDocument.Parse(json);

        Assert.True(JsonElement.DeepEquals(ReadDocument(OutcomeJson), roundTrip.RootElement));
    }

    [Fact]
    public void Binding_checks_preserve_an_adjudicated_nonzero_exit_verdict()
    {
        string observed = OutcomeJson.Replace("\"exitCode\": 0", "\"exitCode\": 42", StringComparison.Ordinal);

        CrucibleBinding binding = new("workspace:alpha", "candidate-a", "suite-b");

        Assert.True(Read(observed).IsPassFor(binding));

        Assert.False(Read(observed.Replace("\"pass\"", "\"fail\"", StringComparison.Ordinal)).IsPassFor(binding));
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("unavailable")]
    [InlineData("cancelled")]
    [InlineData("incomplete")]
    [InlineData("notRun")]
    [InlineData("unknown")]
    public void Nonpassing_verdicts_remain_nonpassing_even_for_the_exact_binding(string verdict)
    {
        CrucibleOutcome outcome = Read(OutcomeJson.Replace("\"pass\"", $"\"{verdict}\"", StringComparison.Ordinal));

        Assert.False(outcome.IsPassFor(new("workspace:alpha", "candidate-a", "suite-b")));

        Assert.Contains($"\"verdict\":\"{verdict}\"", JsonSerializer.Serialize(outcome, CrucibleJsonContext.Default.CrucibleOutcome), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"pass\"", "1")]
    [InlineData("\"pass\"", "\"futureVerdict\"")]
    [InlineData("\"completed\"", "0")]
    [InlineData("\"complete\"", "\"futureOutputState\"")]
    public void Undefined_or_numeric_evidence_tokens_are_rejected(string original, string replacement)
    {
        Assert.Throws<JsonException>(() => Read(OutcomeJson.Replace(original, replacement, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("\"completed\"", "\"unavailable\"")]
    [InlineData("\"complete\"", "\"truncated\"")]
    [InlineData("\"workspaceRevision\": \"candidate-a\"", "\"workspaceRevision\": \"other\"")]
    [InlineData("\"harness-d\"", "null")]
    public void A_claimed_pass_cannot_substitute_for_missing_or_mismatched_evidence(string original, string replacement)
    {
        CrucibleOutcome outcome = Read(OutcomeJson.Replace(original, replacement, StringComparison.Ordinal));

        Assert.False(outcome.IsPassFor(new("workspace:alpha", "candidate-a", "suite-b")));
    }

    [Fact]
    public void Multiple_accounting_references_preserve_unknown_cost_and_subscription_without_USD()
    {
        const string references = """
            [
              { "reference": "priced-call", "kind": "pricedUsage" },
              { "reference": "subscription-call", "kind": "subscriptionCapacity" },
              { "reference": "unpriced-call", "kind": "unknownCost" }
            ]
            """;

        string original = OutcomeJson.Replace("[]", references, StringComparison.Ordinal);

        CrucibleOutcome outcome = Read(original);

        Assert.Equal(3, outcome.Accounting.Count);

        string json = JsonSerializer.Serialize(outcome, CrucibleJsonContext.Default.CrucibleOutcome);

        Assert.True(JsonElement.DeepEquals(ReadDocument(original), ReadDocument(json)));
    }

    private static CrucibleOutcome Read(string json) =>
        Assert.IsType<CrucibleOutcome>(JsonSerializer.Deserialize(json, CrucibleJsonContext.Default.CrucibleOutcome));

    private static JsonElement ReadDocument(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);

        return document.RootElement.Clone();
    }
}
