using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Storage;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed partial class WizardIntelligenceProviderTests
{
    [Theory]
    [InlineData("timeout", 1, "fast", false, InferenceRunStatus.Failed)]
    [InlineData("cancelled", 1, "fast", false, InferenceRunStatus.Failed)]
    [InlineData("unavailable", 1, null, true, InferenceRunStatus.Failed)]
    [InlineData("uneconomic", 0, null, false, InferenceRunStatus.Completed)]
    [InlineData("declined", 1, "fast", true, InferenceRunStatus.Completed)]
    public async Task Metamagic_selection_keeps_unknown_charges_visible_after_a_successful_actor_call(
        string outcome, int sends, string? model, bool reported, InferenceRunStatus expected)
    {
        RecordingTurnRunWriter writer = new();

        var wizard = CreateWizard(new ScriptingChatClient(), turnRunWriter: writer);

        var run = await TurnAccountingHandle.BeginAsync(writer, null, "hub", "chat", "sequence", default);

        await run.RecordChatUsageAsync(writer, "provider", ModelName, 11, 5, 0, 0, new(), default);

        UsageDetails? usage = reported ? new() { InputTokenCount = 31, OutputTokenCount = 3 } : null;

        MetamagicSelectorResult result = new(outcome, null, sends, usage?.InputTokenCount, usage?.OutputTokenCount, 10, 1024)
        {
            Model = model,
            Usage = usage,
        };

        var charge = await RecordSelectionAsync(wizard, result, Guid.NewGuid(), 1, run, "provider");

        await run.CompleteAsync(writer, InferenceRunStatus.Completed, default);

        Assert.Equal(expected, Assert.Single(writer.CompletedRuns).Status);

        if (outcome == "declined")
        {
            Assert.Equal(34, charge?.TotalTokens);

            var selection = Assert.Single(writer.Operations, op => op.Purpose == "metamagic-selection");

            Assert.Equal("fast", selection.Model);

            Assert.Equal(31, selection.InputTokens);

            Assert.Equal(3, selection.OutputTokens);
        }
        else
        {
            Assert.Null(charge);

            Assert.Equal(ModelName, Assert.Single(writer.Operations).Model);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RecordSelectionAsync")]
    private static extern Task<ChatCompletionUsage?> RecordSelectionAsync(WizardIntelligenceProvider wizard,
        MetamagicSelectorResult result, Guid attemptId, int round, TurnAccountingHandle accounting, string provider);
}
