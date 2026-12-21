using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Api.Intelligence.Tools;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using MeAiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace RetroDownfall.Arcanum.Api.Intelligence;

public sealed partial class WizardIntelligenceProvider
{
    private sealed class ToolStrategyRecovery(bool useToolResultGuidance)
    {
        private const string OpenGuidance = "<arcanum_recovery_guidance>";

        private const string CloseGuidance = "</arcanum_recovery_guidance>";

        private static string EscapeGuidance(string output) =>
            output.Replace(OpenGuidance, "&lt;arcanum_recovery_guidance>", StringComparison.Ordinal)
                .Replace(CloseGuidance, "&lt;/arcanum_recovery_guidance>", StringComparison.Ordinal);

        private static string WithGuidance(string output, string guidance) =>
            $"{output}\n\n{OpenGuidance}\n{guidance}\n{CloseGuidance}";

        // Scope the static hint to one physical send. Keep the provider's role order
        // and restore the original observation even on cancellation or fallback.
        internal sealed class DiscoveryHint(FunctionResultContent result, string original) : IDisposable
        {
            public void Dispose() => result.Result = original;
        }

        internal static DiscoveryHint? ProjectDiscovery(List<MeAiChatMessage> messages,
            (string CallId, MeAiChatMessage Message, bool IsRead, MetamagicReadPair? Pair)? discovery)
        {
            // A duplicate-history reference can retain the call ID but no longer contains the discovery.
            if (discovery is not { } target || messages is not [.., { Role: var role,
                Contents: [FunctionResultContent { Result: string output } result] }]
                || !ReferenceEquals(messages[^1], target.Message) || role != ChatRole.Tool
                || result.CallId != target.CallId || string.IsNullOrWhiteSpace(output)) return null;

            result.Result = WithGuidance(EscapeGuidance(output), target.Pair is { } pair
                ? MetamagicAttempt.Suggest(pair, target.IsRead) : target.IsRead
                ? MetamagicManifest.ReadDiscoveryInstruction : MetamagicManifest.DiscoveryInstruction);

            return new(result, output);
        }

        private MeAiChatMessage? _guidance;

        private (MeAiChatMessage Message, FunctionResultContent Content, string Output, string Advice)? _toolGuidance;

        private bool _offeredAlternative;

        internal bool OfferedAlternative => _offeredAlternative;

        internal void EscapeToolResults(List<MeAiChatMessage> messages, int firstMessage = 0)
        {
            if (!useToolResultGuidance) return;

            for (int index = firstMessage; index < messages.Count; index++)
            {
                if (messages[index].Role != ChatRole.Tool) continue;

                foreach (AIContent content in messages[index].Contents)
                {
                    if (content is not FunctionResultContent { Result: string output } result) continue;

                    result.Result = EscapeGuidance(output);
                }
            }
        }

        internal bool PreserveGuidanceAfterTrim(List<MeAiChatMessage> messages)
        {
            if (_toolGuidance is not { } guidance || messages.Any(message => ReferenceEquals(message, guidance.Message))) return false;

            guidance.Content.Result = guidance.Output;

            _toolGuidance = null;

            AddSystemGuidance(messages, guidance.Advice);

            return true;
        }

        internal void CompleteProviderRound(List<MeAiChatMessage> messages)
        {
            if (_toolGuidance is { } guidance)
            {
                guidance.Content.Result = guidance.Output;

                _toolGuidance = null;
            }

            if (useToolResultGuidance) RemoveSystemGuidance(messages);
        }

        private void AddSystemGuidance(List<MeAiChatMessage> messages, string text)
        {
            _guidance = new MeAiChatMessage(ChatRole.System, text);

            messages.Add(_guidance);
        }

        internal void RemoveSystemGuidance(List<MeAiChatMessage> messages)
        {
            if (_guidance is null) return;

            int index = messages.FindIndex(message => ReferenceEquals(message, _guidance));

            if (index >= 0) messages.RemoveAt(index);

            _guidance = null;
        }

        internal static Error? ReconciliationDependency(IReadOnlyList<TurnFailureEvidence>? observations)
        {
            TurnFailureEvidence? dependency = observations?.FirstOrDefault(
                static fact => fact.NextAction == TurnRecoveryAction.ReconcileTool && fact.InvocationId is not null);

            if (dependency is not null)
            {
                return new Error(ErrorCodes.Hub.ToolReconciliationRequired,
                    "Inspect the recorded tool invocation disposition in the current Session before continuing.")
                { FailureEvidence = dependency };
            }

            dependency = observations?.FirstOrDefault(static fact =>
                fact.Effect == TurnEffectState.Unknown || fact.NextAction == TurnRecoveryAction.ReconcileTool);

            if (dependency is null) return null;

            string message = dependency.Output is null
                ? "Tool completion is unresolved. Inspect the current workspace or Session before continuing."
                : "Tool completion is unresolved. Inspect the retained diagnostics and reconcile the current workspace before continuing.";

            return new Error(ErrorCodes.Hub.ToolReconciliationRequired, message) { FailureEvidence = dependency };
        }

        internal bool Offer(
            List<MeAiChatMessage> messages,
            int firstToolExchangeMessage,
            ChatOptions options,
            ToolLoopProgressDetector progress,
            IReadOnlyList<ToolLoopProgressEntry> round,
            IReadOnlyList<TurnFailureEvidence>? observations,
            IReadOnlyDictionary<string, bool>? readableCheckOutputs,
            bool externalOperationErrorsOnly,
            bool roundCompletedSuccessfully,
            bool repeated,
            bool protectedContent,
            bool terminalReadFailure = false)
        {
            RemoveSystemGuidance(messages);

            EscapeToolResults(messages, firstToolExchangeMessage);

            if (!repeated && !progress.ReacquiredEvictedRound) _offeredAlternative = false;

            if (protectedContent || progress.ReacquiredEvictedRound || (repeated && _offeredAlternative))
                return false;

            string? advice = terminalReadFailure
                ? "Do not request another tool. Give the user's requested failure response now in the requested format."
                : observations?.Select(fact => AdviseFailure(fact, options, progress, readableCheckOutputs, repeated))
                    .FirstOrDefault(static guidance => guidance is not null);

            if (repeated && advice is null
                && round.Any(entry => IsWorkspaceTool(entry.ToolName) && IsNativeObservation(options, entry.ToolName)))
            {
                string? diagnostic = ChooseObservation(options, progress, repeated: true);

                if (diagnostic is not null)
                    advice = $"Use {diagnostic} for a different authorized workspace observation. Identify any information or authority needed to continue.";
                else if (roundCompletedSuccessfully
                    && round.All(entry => IsWorkspaceTool(entry.ToolName) && IsNativeObservation(options, entry.ToolName)))
                    advice = "Continue the task with the evidence already available. If you need more information, inspect a different path or range, or refine your search.";
            }

            string prefix = terminalReadFailure
                ? "Arcanum recovery guidance. The prerequisite read failed."
                : repeated
                    ? "Arcanum recovery guidance. The workspace evidence returned unchanged."
                    : "Arcanum recovery guidance. Use the current observation to revise the next action.";

            if (repeated && advice is null
                && round.All(entry => ToolExecutionPipeline.ResolveRegisteredFunction(options, entry.ToolName) is ArcanumReadUrlTool))
            {
                prefix = "Arcanum recovery guidance. The external observation returned unchanged.";
                advice = "Do not repeat the same URL request. Continue with authorized workspace evidence if relevant, or answer with the evidence already available and report any missing external evidence.";
            }

            if (repeated && advice is null && roundCompletedSuccessfully
                && round.All(static entry => entry.CompletedObservation && entry.WorkspaceCheckPassed is not false))
            {
                // MCP completion and the read-only hint support advice about repetition. The
                // tool's text does not establish that the tests it ran passed.
                prefix = "Arcanum recovery guidance. The repeated tool results are unchanged.";
                advice = "Use the existing result to continue the task or finish your response. If you need more evidence, choose a different check or verify a new change.";
            }

            if (repeated && advice is null && externalOperationErrorsOnly)
            {
                prefix = "Arcanum recovery guidance. The external operation returned the same error.";
                advice = "Make a different authorized observation or answer with the evidence already available and identify what remains unknown.";
            }

            if (advice is null) return false;

            string guidance = $"{prefix} {advice}";

            if (!TryAppendToToolResult(messages, firstToolExchangeMessage, guidance))
                AddSystemGuidance(messages, guidance);

            _offeredAlternative |= repeated;

            return true;
        }

        private bool TryAppendToToolResult(List<MeAiChatMessage> messages, int firstMessage, string guidance)
        {
            if (!useToolResultGuidance) return false;

            // Ollama's Qwen renderer moves system messages to the front. Keep the advisory note
            // at the end of the latest exchange without changing call ids or the round's evidence witnesses.
            for (int index = messages.Count - 1; index >= firstMessage; index--)
            {
                MeAiChatMessage message = messages[index];

                if (message.Role != ChatRole.Tool
                    || message.Contents is not [FunctionResultContent { Result: string output } result]) continue;

                _toolGuidance = (message, result, output, guidance);

                result.Result = WithGuidance(output, guidance);

                return true;
            }

            return false;
        }

        private static string? AdviseFailure(
            TurnFailureEvidence fact, ChatOptions options, ToolLoopProgressDetector progress,
            IReadOnlyDictionary<string, bool>? readableCheckOutputs, bool repeated)
        {
            if (fact.ToolName is not { } name || !IsWorkspaceTool(name)) return null;

            bool isCheck = name == ToolRiskClassifier.WorkspaceCheckToolName;

            bool compactCheck = false;

            if (fact.Output is { ToolName: ToolRiskClassifier.ReadToolOutputToolName } output
                && Guid.TryParseExact(output.Handle, "N", out _)
                && output.Streams.Contains("diagnostics", StringComparer.Ordinal)
                && (isCheck ? readableCheckOutputs?.TryGetValue(output.Handle, out compactCheck) == true
                    : IsNativeObservation(options, output.ToolName))
                && (!repeated || !progress.RecentlyObserved(output.ToolName)))
            {
                if (compactCheck)
                    return $"Use the structured {name} diagnostics to revise the action. If the console output is needed, call {output.ToolName} with handle {output.Handle}, stream diagnostics, and offset 0. Follow nextOffset for additional pages.";

                return $"Inspect the failed {name} using {output.ToolName} with handle {output.Handle}, stream diagnostics, and offset 0. Follow nextOffset to the relevant evidence before revising the action.";
            }

            if (fact.NextAction == TurnRecoveryAction.CorrectArguments
                && options.Tools?.OfType<AIFunction>().Any(tool => tool.Name == name) == true)
            {
                return $"Validate the {name} arguments against its current schema and correct the invalid values before using it again.";
            }

            if (fact.NextAction == TurnRecoveryAction.UseAuthorizedScope && !repeated)
            {
                return $"The requested {name} scope was refused. Use only an already-authorized scope or identify the missing authority.";
            }

            if (fact.NextAction is not (TurnRecoveryAction.InspectWorkspace or TurnRecoveryAction.ReadToolOutput))
                return null;

            bool patch = name == ToolRiskClassifier.ApplyPatchToolName;

            if (patch && IsNativeObservation(options, "read_file") && (!repeated || !progress.RecentlyObserved("read_file")))
            {
                return "Refresh the affected file with read_file before rebuilding the patch from the current contents.";
            }

            string? diagnostic = ChooseObservation(options, progress, repeated);

            return diagnostic is null
                ? null
                : $"Inspect the current workspace with {diagnostic} before revising {name}. Verify the revised action against the new observation.";
        }

        private static string? ChooseObservation(ChatOptions options, ToolLoopProgressDetector progress, bool repeated)
        {
            foreach (string name in new[] { "list_directory", ToolRiskClassifier.SearchWorkspaceToolName, "read_file" })
            {
                if (IsNativeObservation(options, name) && (!repeated || !progress.RecentlyObserved(name))) return name;
            }

            return null;
        }

        private static bool IsNativeObservation(ChatOptions options, string name) =>
            ToolExecutionPipeline.ResolveRegisteredFunction(options, name) is { } function
            && ReadOnlyToolProvenance.IsCurrent(function);

        private static bool IsWorkspaceTool(string name) => name is
            "read_file" or "list_directory" or "write_file" or "edit_file" or ToolRiskClassifier.SearchWorkspaceToolName
            or ToolRiskClassifier.WorkspaceCheckToolName or ToolRiskClassifier.ApplyPatchToolName
            or ToolRiskClassifier.ReadToolOutputToolName;
    }
}
