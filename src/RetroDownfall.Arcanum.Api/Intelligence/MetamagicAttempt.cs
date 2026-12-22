using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using OpenAI.Chat;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Security;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicOutcome;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicStrategy;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Work owns the immutable selection and duplicate fence. It never holds an executable proposal.</summary>
internal sealed class MetamagicSelection(MetamagicHarness harness, string workspace, bool observeChecks = false,
    MetamagicBinding? binding = null, Func<CancellationToken, Task<bool>>? recheck = null, byte[]? witnessKey = null, string? fixtureSnapshot = null)
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    private int _sequenceCorrection;

    internal bool TryClaimSequenceCorrection() => Interlocked.Exchange(ref _sequenceCorrection, 1) == 0;

    internal byte[] WitnessKey { get; } = witnessKey ?? RandomNumberGenerator.GetBytes(32);

    internal MetamagicHarness Harness { get; } = harness;

    internal string Workspace { get; } = workspace;

    internal bool ObserveChecks { get; } = observeChecks;

    internal bool LocalFirstTurn { get; init; }

    internal int? DisplacedTokens { get; private init; }

    internal int? FallbackTokens { get; private init; }

    internal string? FixtureSnapshot { get; } = fixtureSnapshot;

    internal async Task<bool> IsValidAsync(ChatClientLease lease, LocalRuntimeInspector? inspector,
        ArcanumSettings settings, CancellationToken ct)
    {
        if (binding is null) return recheck is null || await recheck(ct).ConfigureAwait(false);

        return inspector is not null && recheck is not null
            && await MatchesRuntimeAsync(inspector, settings, lease.Provider, lease.ResolvedModel, binding.Model, binding.Lease, ct).ConfigureAwait(false)
            && await recheck(ct).ConfigureAwait(false);
    }

    internal static async Task<bool> MatchesRuntimeAsync(LocalRuntimeInspector inspector, ArcanumSettings settings,
        ProviderSettings provider, string model, string digest, string expectedLease, CancellationToken ct)
    {
        if (provider.LocalRuntimeId is not { Length: > 0 } id
            || !Uri.TryCreate(provider.Endpoint, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttp || endpoint.AbsolutePath.TrimEnd('/') != "/v1"
            || !IPAddress.TryParse(endpoint.IdnHost, out var ip) || !IPAddress.IsLoopback(ip)) return false;

        var matches = settings.LocalRuntimes.Where(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();

        if (matches is not [{ Adapter: LocalRuntimeAdapterCatalog.Ollama } runtime]
            || !LocalRuntimeAdapterCatalog.TryGetManagementUri(runtime, out var management)
            || management!.AbsolutePath != "/" || endpoint.GetLeftPart(UriPartial.Authority) != management.GetLeftPart(UriPartial.Authority))
            return false;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);

        deadline.CancelAfter(TimeSpan.FromMilliseconds(500));

        try
        {
            var inspection = await inspector.InspectAsync(settings, id, deadline.Token).ConfigureAwait(false);

            if (inspection.IsFailure) return false;

            var evidence = inspection.Value;

            string lease = MetamagicVerifier.Hash(string.Join("\n", provider.Name, provider.Endpoint, model, id, evidence.RuntimeVersion));

            return lease == expectedLease && evidence.LoadedModels.Where(m => m.Name == model).Take(2).ToArray()
                is [{ Digest: { } actual }] && (actual == digest || actual == "sha256:" + digest);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    // Installed revisions qualify native reads. The full catalog still owns provider cost and cache identity.
    internal static string? OperationDigest(ChatOptions options, string name = "read_file")
    {
        if (options.Tools is null) return null;

        AITool? match = null;

        foreach (var tool in options.Tools)
        {
            if (!string.Equals(tool.Name, name, StringComparison.OrdinalIgnoreCase)) continue;

            if (match is not null || tool.Name != name || tool is not McpBridgeTool) return null;

            match = tool;
        }

        return match is null ? null : PromptCachePlanner.ComputeToolSchemaDigest([match]).ToLowerInvariant();
    }

    internal bool Compatible(ChatOptions options, string root, out string? schema)
    {
        schema = OperationDigest(options, ObserveChecks ? "workspace_check" : "read_file");

        return schema is not null && (binding is null || (MetamagicVerifier.Hash(root) == binding.Workspace
            && string.Equals(schema, binding.Tools, StringComparison.OrdinalIgnoreCase)));
    }

    internal Func<CancellationToken, Task<bool>>? CheckAuthority => recheck;

    internal bool Reserve(string callId)
    {
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callId)));

        lock (_seen)
        {
            return _seen.Add(digest);
        }
    }

    private static MetamagicHarness? CompileFixture(string? wire)
    {
        if (wire is not { Length: > 0 and <= 16384 }) return null;

        var parsed = MetamagicJson.Read(wire, MetamagicJson.Default.MetamagicManifest);

        if (parsed.IsFailure) return null;

        var compiled = parsed.Value.Compile();

        return compiled.IsSuccess ? compiled.Value : null;
    }

    // An isolated operator needs the exact host schema before signing. The provider projection is lossy.
    internal static bool ObserveOrdinaryTools(IConfiguration? configuration) =>
        configuration?["ASPNETCORE_ENVIRONMENT"] == "Testing"
        && configuration["ARCANUM_TEST_IN_MEMORY_CREDENTIALS"] == "1"
        && configuration["ARCANUM_METAMAGIC_GRADER_PUBLIC_KEY"] is { Length: > 0 }
        && configuration["ARCANUM_METAMAGIC_QUALIFICATION"] is null;

    internal static MetamagicSelection? Capture(IConfiguration? configuration, PingRequest request)
    {
        if (configuration?["ARCANUM_TEST_IN_MEMORY_CREDENTIALS"] != "1"
            || configuration["ASPNETCORE_ENVIRONMENT"] != "Testing"
            || request.SessionId is null || request.ForwardClientTools || InferenceContextBuilder.HasStatelessMessages(request)
            || configuration?["ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE"] is not { } root
            || !Path.IsPathFullyQualified(root)) return null;

        string? mode = configuration["ARCANUM_METAMAGIC_QUALIFICATION"];

        MetamagicHarness? harness = mode switch
        {
            "baseline" or "build-serial" => MetamagicHarness.Baseline,
            "build-test" => MetamagicHarness.BuildTest,
            "build-verify" => MetamagicHarness.BuildVerify,
            "context" => MetamagicHarness.Context,
            "retained" => MetamagicHarness.Retained,
            "search-v2" => CompileFixture(configuration["ARCANUM_METAMAGIC_MANIFEST"]),
            "guarded" => MetamagicHarness.Guarded,
            "plan-v2" => MetamagicHarness.ReadPlan,
            "chain-v2" => MetamagicHarness.ReadChain,
            "selector-abstain-v2" => MetamagicHarness.SelectionAbstain,
            "selector-fixed-v2" => MetamagicHarness.SelectionFixed,
            "selector-fast-v2" => MetamagicHarness.SelectionFast,
            "combined" => MetamagicHarness.Combined,
            "history-v2" => MetamagicHarness.History,
            "recent-v2" => MetamagicHarness.Recent,
            "history-combined-v2" => MetamagicHarness.HistoryCombined,
            _ => null,
        };

        // Only the isolated Testing owner shares the key with its independent transport observer.
        string? key = configuration["ARCANUM_METAMAGIC_WITNESS_KEY"];

        string? pin = configuration["ARCANUM_METAMAGIC_FIXTURE_SNAPSHOT"];

        if (pin is not { Length: 64 } || !pin.All(char.IsAsciiHexDigit)) pin = null;

        if (mode == "build-verify" && pin is null) return null;

        return harness is null ? null : new(harness, root, mode is "build-serial" or "build-test" or "build-verify",
            witnessKey: key is { Length: 64 } && key.All(char.IsAsciiHexDigit) ? Convert.FromHexString(key) : null,
            fixtureSnapshot: pin)
        {
            DisplacedTokens = TrainingEstimate("ARCANUM_METAMAGIC_TRAINING_DISPLACED_TOKENS"),
            FallbackTokens = TrainingEstimate("ARCANUM_METAMAGIC_TRAINING_FALLBACK_TOKENS"),
        };

        int? TrainingEstimate(string name) =>
            int.TryParse(configuration[name], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int value) && value > 0 ? value : null;
    }
}

/// <summary>One interpreter per eligible lease and tool negotiation, including compatibility restarts.</summary>
internal sealed partial class MetamagicAttempt(McpBridgeTool nativeTool, string workspace, MetamagicSelection selection,
    Func<bool>? bindingCurrent = null)
{
    // The internal MCP receiver has its own execution context. Capture the owner
    // explicitly for pre-start checks and require ambient identity in Wizard itself.
    private Func<bool>? CheckReadBinding { get; init; }

    private Func<bool>? CheckLaunchBinding { get; init; }

    private const string Control = "metamagic";

    private const string Read = "read_file";

    private const string Check = "workspace_check";

    private const string BuildControl = """
        {"version":1,"when":"buildSucceeded","target":"CheckedTests.csproj","action":{
          "tool":"workspace_check","arguments":{"profile":"dotnet-test","options":{"configuration":"release"}}}}
        """;

    private const string VerifyControl = """
        {"version":2,"when":"buildSucceeded","target":"CheckedTests.csproj","action":{
          "tool":"workspace_check","arguments":{"profile":"dotnet-test","options":{"configuration":"release"}}},
          "then":{"when":"requiredTestPassed","tool":"workspace_check",
          "arguments":{"profile":"dotnet-test","options":{"configuration":"debug"}}}}
        """;

    private static readonly JsonElement VerifyProposal = JsonElement.Parse(VerifyControl);

    private static readonly JsonElement DebugOptions = JsonElement.Parse("""{"configuration":"debug"}""");

    private static readonly JsonElement BuildProposal = JsonElement.Parse(BuildControl);

    private static readonly JsonElement ReleaseOptions = JsonElement.Parse("""{"configuration":"release"}""");

    private static FunctionCallContent CheckCall(string id, string profile, bool debug = false) => new(id, Check, new Dictionary<string, object?>
    {
        ["profile"] = profile,
        // Preserve an object through both the journal writer and MEAI payload fingerprint.
        ["options"] = debug ? DebugOptions : ReleaseOptions,
    });

    private const int MaxProposalBytes = MetamagicPlan.MaxControlBytes;

    private readonly MetamagicHarness _harness = selection.Harness;

    private sealed record Batch(int Round, MetamagicNode Tools, Proposal? Proposal);

    internal abstract record Proposal(int Round);

    private MetamagicNode? _model;

    private readonly Lock _settlement = new();

    private Batch? _batch;

    private bool _issued;

    internal bool IsSearch => _harness.Manifest is not null;

    internal bool GuardMissed => ProposalOutcome == "authored" && PlanOutcome is
        "guardMiss" or "unconfirmed" or "ineligible" or "receiptMismatch" or "duplicate" or "inputUnavailable";

    internal string InputOutcome => ProposalOutcome switch
    {
        "authored" => "bound",
        "inputUnavailable" => "unavailable",
        "absent" or "rejected" or "retained" or "notOffered" or "retired" => "notRequested",
        _ => "unknown",
    };

    internal string Revision => _harness.Digest;

    internal MetamagicHistory? History { get; } = selection.Harness.Entry.Strategy switch
    {
        RelevantHistoryV2 => new(false),
        RecentHistoryV2 => new(true),
        _ => null,
    };

    private HashSet<MetamagicLiteral>? _remainingReads;

    private (MetamagicLiteral First, MetamagicLiteral Second, bool HasFallback)? LiteralPair { get; init; }

    internal MetamagicReadPair? RequestedPair { get; private init; }

    private bool _conditionalRetired;

    internal bool RequiresPrerequisite => LiteralPair is { HasFallback: true } && _harness.Manifest?.UsesTerminalFallback == true;

    internal bool ConfirmedPrerequisite(ToolExecutionPipeline.ConfirmedNativeRead? receipt) =>
        LiteralPair is { } pair && receipt is not null && receipt.ReceiptId != Guid.Empty
        && receipt.Evidence.Input.RelativePath == pair.First.RelativePath
        && receipt.Evidence.StartLine == pair.First.StartLine && receipt.Evidence.EndLine == pair.First.EndLine;

    // Disclosure and reconciliation still run through the Wizard's normal failure path.
    // A completed, native lookup is the only evidence for this specific advice.
    internal bool ShouldStopAfterMissing(ToolExecutionPipeline.ProcessedToolCall call, TurnFailureEvidence? failure) =>
        RequiresPrerequisite && _batch is { Round: 0 }
        && call is { ToolName: Read, Denied: false, ToolOutcome.Code: ToolOutcomeCode.NotFound, NativeRead: null }
        && failure is { ToolName: Read, ToolRound: 0, ToolIndex: 0, Phase: TurnFailurePhase.ToolExecution,
            Effect: TurnEffectState.Completed, NextAction: TurnRecoveryAction.InspectWorkspace }
        && bindingCurrent?.Invoke() == true;

    internal bool RetireDeclaration => _conditionalRetired || PlanBudgetSpent || (History is not null && _issued);

    internal bool PlanBudgetSpent => _authors >= MaxAuthors || _plannedReads > MaxPlannedReads - 2;

    internal Func<CancellationToken, Task<bool>>? CheckAuthority =>
        bindingCurrent is null ? selection.CheckAuthority : CheckPlanAuthorityAsync;

    private async Task<bool> CheckPlanAuthorityAsync(CancellationToken token)
    {
        if (selection.CheckAuthority is { } check && !await check(token).ConfigureAwait(false)) return false;

        return (CheckReadBinding ?? bindingCurrent)?.Invoke() == true && _selectorCurrent?.Invoke() != false;
    }

    internal string FallbackReason => _harness.Next(_harness.Entry, Prepared).Strategy == WizardV1
        ? "notOffered" : _issued ? "consumed" :
        _harness == MetamagicHarness.Retained || _harness.Manifest?.Plan == "retained" ? "retained" : "noPlan";

    // One literal edge from the sole provider call in R to a native action in R+1.
    internal abstract record Decision(Guid Id, int Round) : Proposal(Round)
    {
        internal string CallId => $"metamagic_{Id:N}";

        internal abstract FunctionCallContent CreateCall();
    }

    internal sealed record ReadDecision(Guid Id, int Round, ReadArguments Predecessor, ReadArguments Successor,
        NativeReadFileInput Input, string? PlanFingerprint = null, string? NodeId = null) : Decision(Id, Round)
    {
        internal override FunctionCallContent CreateCall() => Successor.CreateCall(CallId);
    }

    internal sealed record BuildDecision(Guid Id, int Round, string Snapshot) : Decision(Id, Round)
    {
        internal bool Verify { get; init; }

        internal override FunctionCallContent CreateCall() => CheckCall(CallId, "dotnet-test", Verify);
    }

    private sealed record RequiredTest(int Round, NativeCheckEvidence Build) : Proposal(Round);

    internal sealed record Callback(Decision Decision, Guid PredecessorReceipt,
        NativeReadFileInput? Prerequisite = null, NativeCheckBinding? Build = null)
    {
        internal IReadOnlyList<NativeReadFileInput> Ancestors { get; init; } = [];

        internal bool TerminalSequenceRead { get; init; }
    }

    internal bool TryConsume(Callback callback)
    {
        if (_harness.UsesReadPlans != (callback.Decision is ReadDecision { PlanFingerprint: not null })) return false;

        // Never hold the transition lock across filesystem or live authority checks.
        var reservation = Volatile.Read(ref _pending);

        if (!ReferenceEquals(reservation?.Action, callback)) return false;

        bool current = bindingCurrent?.Invoke() != false && _selectorCurrent?.Invoke() != false && InputsCurrent(callback);

        lock (_settlement)
        {
            if (!ReferenceEquals(_pending, reservation)) return false;

            _pending = null;

            if (current)
            {
                _batch = reservation.Next;

                if (IsSearch && _batch is null)
                {
                    EligibleCount = 0;

                    PlanOutcome = "consumed";
                }
            }

            return current;
        }
    }

    private bool InputsCurrent(Callback callback) => callback.Decision switch
    {
        ReadDecision read => callback.Prerequisite?.IsCurrent() == true && read.Input.IsCurrent()
            && callback.Ancestors.All(static input => input.IsCurrent()),
        BuildDecision build => callback.Build is not null && build.Snapshot == NativeCheckObservation.Snapshot(workspace),
        _ => false,
    };

    internal NativeCheckObservation? Observe(FunctionCallContent call, Proposal? proposal, Callback? callback)
    {
        if (!selection.ObserveChecks || call.Name != Check) return null;

        string? source = (proposal as BuildDecision)?.Snapshot ?? callback?.Build?.Snapshot
            ?? NativeCheckObservation.Snapshot(workspace);

        return source is null ? null : new(source, callback?.Build)
        {
            DecisionId = (proposal as BuildDecision)?.Id ?? callback?.Decision.Id ?? Guid.Empty,
            Configuration = callback?.Decision is BuildDecision { Verify: true }
                || (callback is null && selection.FixtureSnapshot is not null
                    && call.Arguments?.TryGetValue("options", out var value) == true
                    && value is JsonElement options && JsonElement.DeepEquals(options, DebugOptions))
                ? "debug" : "release",
            BindingCurrent = CheckLaunchBinding,
        };
    }

    private Func<MetamagicOperation, MetamagicDisposition>? Assess { get; init; }

    internal MetamagicDisposition CurrentAccess => Assess?.Invoke(selection.ObserveChecks
        ? MetamagicOperation.WorkspaceCheck : MetamagicOperation.Read)
        ?? (bindingCurrent?.Invoke() == false ? MetamagicDisposition.StalePrerequisite : MetamagicDisposition.Eligible);

    internal bool CanProjectHistory => History is not null && Assess?.Invoke(MetamagicOperation.History) == MetamagicDisposition.Eligible;

    internal static MetamagicAttempt? TryCreate(
        MetamagicSelection selection, ChatClientLease lease, ChatOptions options,
        ToolExecutionPipeline.TurnContext context, PingRequest request, bool delegated, bool spell,
        Func<bool> protectedInputs, out MetamagicDisposition disposition)
    {
        disposition = MetamagicDisposition.UnsupportedRequest;

        if (!lease.UsesOpenAiChatAdapter || request.ForwardClientTools || spell
            || context.WorkspaceRoot is not { } root
            || lease.Provider.Type != AiProviderKind.OpenAICompatible
            || !Uri.TryCreate(lease.Provider.Endpoint, UriKind.Absolute, out Uri? endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttp
            || !IPAddress.TryParse(endpoint.IdnHost, out IPAddress? address) || !IPAddress.IsLoopback(address)
            || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0
            || endpoint.AbsolutePath.TrimEnd('/') != "/v1") return null;

        var independent = selection.Harness.IndependentReads(request.Prompt);

        if (!independent.IsEmpty && (request.ParallelToolCalls == false || options.AllowMultipleToolCalls == false)) return null;

        var pair = independent.IsEmpty ? selection.Harness.ConditionalReads(request.Prompt) : null;

        if (independent.IsEmpty && selection.Harness.Manifest?.Scope == "reads" && pair is null) return null;

        disposition = MetamagicDisposition.DeniedOperation;

        string name = selection.ObserveChecks ? Check : Read;

        var operation = selection.ObserveChecks ? MetamagicOperation.WorkspaceCheck : MetamagicOperation.Read;

        if (ToolExecutionPipeline.ResolveRegisteredFunction(options, name) is not McpBridgeTool native
            || !WorkspacePathPolicy.TryCanonicalize(root, out string? canonicalRoot, out bool exists) || !exists
            || !WorkspacePathPolicy.TryCanonicalize(selection.Workspace, out string? canonicalFixture, out bool fixtureExists) || !fixtureExists
            || !string.Equals(canonicalRoot, canonicalFixture, StringComparison.Ordinal)) return null;

        disposition = MetamagicDisposition.StalePrerequisite;

        var owner = InferenceWorkAttempt.Current;

        if (owner is null || !selection.Compatible(options, canonicalRoot!, out var schema)) return null;

        var claim = context.ClaimLease;

        string endpointName = lease.Provider.Endpoint;

        MetamagicDisposition Evaluate(MetamagicOperation action, bool registered)
        {
            var facts = new MetamagicAccess(context.Invocation?.Surface,
                LocalActor: lease.Provider.Type == AiProviderKind.OpenAICompatible && lease.Provider.Endpoint == endpointName,
                Delegated: delegated || context.Invocation?.GuildBinding is not null || context.GuildTools is not null,
                Protected: context.ProtectedContent || protectedInputs(),
                RestrictedWorkspace: context.CampaignId is not null || context.SanctumEnabled || context.SanctumPolicyUnreadable,
                WorkCurrent: ReferenceEquals(owner.Work.Metamagic, selection) && !owner.WasSteered
                    && !owner.Work.StopToken.IsCancellationRequested && !owner.Token.IsCancellationRequested,
                ClaimCurrent: ReferenceEquals(claim, context.ClaimLease) && claim is { IsExecutable: true, HoldsActiveExecution: true },
                ReadAvailable: registered && native.OwnsNativeReadFile,
                CheckAvailable: registered && native.OwnsWorkspaceCheckResult && context.WorkspaceWrite is null,
                LocalSessionCreated: selection.LocalFirstTurn && context.Invocation is { HasAuthenticatedWorkspaceTurn: true } actor
                    && actor.Campaign == CanonicalCampaignContext.GlobalOnly
                    && context.PersistedSessionId is { } session && session != Guid.Empty && session == request.SessionId
                    && context.AssistantEntryId is { } assistant && assistant != Guid.Empty
                    && claim is not null && session == claim.Claim.SessionId && assistant == claim.FutureAssistantEntryId);

            return facts.Decide(action);
        }

        MetamagicDisposition Recheck(MetamagicOperation action) => Evaluate(action,
            ReferenceEquals(native, ToolExecutionPipeline.ResolveRegisteredFunction(options, name))
            && schema == MetamagicSelection.OperationDigest(options, name));

        bool Live() => Recheck(operation) == MetamagicDisposition.Eligible;

        bool Current() => ReferenceEquals(owner, InferenceWorkAttempt.Current) && Live();

        bool OwnsEffect() => owner.Work.OwnsToolEffect(owner) && Live();

        disposition = Evaluate(operation, registered: true);

        if (disposition != MetamagicDisposition.Eligible) return null;

        if (selection.Harness.VerifiesBuild && (selection.FixtureSnapshot is null
            || NativeCheckObservation.Snapshot(canonicalRoot!) != selection.FixtureSnapshot))
        {
            disposition = MetamagicDisposition.StalePrerequisite;

            return null;
        }

        return new(native, canonicalRoot!, selection, Current)
        {
            Assess = Recheck,
            LiteralPair = pair,
            RequestedPair = selection.Harness.RequestedSequence(request.Prompt),
            _remainingReads = independent.IsEmpty ? null : [.. independent],
            CheckReadBinding = OwnsEffect,
            CheckLaunchBinding = selection.ObserveChecks ? OwnsEffect : null,
        };
    }

    internal ChatOptions DescribeToProvider(ChatOptions nativeOptions)
    {
        if (PlanBudgetSpent || _harness.Next(_harness.Entry, Prepared).Strategy == WizardV1
            || CurrentAccess != MetamagicDisposition.Eligible) return nativeOptions;

        if (_remainingReads is not null)
        {
            ChatOptions batch = nativeOptions.Clone();

            batch.AllowMultipleToolCalls = true;

            return batch;
        }

        string hint = _harness.Manifest?.Prompt switch
        {
            "hint" => " If the next read is already known, propose it now with exact arguments. If the result determines the target, wait.",
            "conditional" or "precise" => MetamagicManifest.ConditionalInstruction,
            _ => "",
        };

        ChatOptions provider = nativeOptions.Clone();

        provider.Tools = nativeOptions.Tools!.Select(tool =>
            !ReferenceEquals(tool, nativeTool) ? tool
                : selection.ObserveChecks ? new CheckDeclaration(nativeTool, _harness.VerifiesBuild)
                : UsesSequence ? new SequenceDeclaration(nativeTool)
                : _harness.UsesReadPlans ? new PlanDeclaration(nativeTool, _harness.RepeatsReads, SupportsSelection, hint)
                : new ReadDeclaration(nativeTool, hint, _harness.Manifest)).ToList();

        // Keep the provider guidance on the same budgeted projection as the optional declaration.
        if (UsesSequence && provider.Tools.Any(tool => tool is SequenceDeclaration))
        {
            provider.Instructions = string.IsNullOrEmpty(nativeOptions.Instructions)
                ? MetamagicManifest.SequenceInstruction
                : nativeOptions.Instructions + "\n\n" + MetamagicManifest.SequenceInstruction;
        }

        return provider;
    }

    internal ChatOptions AfterProposal(ChatOptions nativeOptions)
    {
        if (_remainingReads is not null || !_conditionalRetired || (!LiteralPair.HasValue && _harness.Manifest?.Prompt != "precise")) return nativeOptions;

        // Only the provider sees this presentation hint. Dispatch still resolves the original registered function.
        ChatOptions provider = nativeOptions.Clone();

        provider.Tools = nativeOptions.Tools!.Select(tool =>
            ReferenceEquals(tool, nativeTool) ? new ResponseDeclaration(nativeTool) : tool).ToList();

        return provider;
    }

    internal void Prepare(ContextMaterializationLedger ledger, int toolRounds)
    {
        _invalidSequence = false;

        // Once a result exists the conditional pair has already reached its decision boundary.
        _conditionalRetired |= toolRounds > 0 && (_remainingReads is not null || LiteralPair.HasValue || _harness.Manifest?.Prompt is "conditional" or "precise");

        // Any new provider pass, including a cache retry, retires the entire prior plan.
        if (toolRounds > 0 && _harness.Entry.Strategy == CompactWorkspaceV1) ledger.CompactOptionalWorkspace();

        lock (_settlement)
        {
            _batch = null;

            _pending = null;

            _choice = null;

            _selectorCurrent = null;

            PlanOutcome = null;
        }

        ProposalOutcome = "unknown";

        EligibleCount = null;

        _model = _harness.Next(_harness.Entry, Prepared);
    }

    internal Callback? Settle(int round, ToolExecutionPipeline.ConfirmedNativeRead? receipt, bool mayReuse,
        NativeCheckEvidence? check = null)
    {
        lock (_settlement)
        {
            if (_batch is not { } batch || batch.Round != round) return null;

            _batch = null;

            EligibleCount = 0;

            var callback = SettleBatch(batch, receipt, mayReuse, check);

            if (callback is not null)
            {
                EligibleCount = 1;

                if (batch.Proposal is ReadDecision || (batch.Proposal is BuildDecision && !_harness.VerifiesBuild))
                    Volatile.Write(ref _pending, new Reservation(callback, null));
            }
            else if ((SupportsSelection || IsSearch) && batch.Proposal is null) PlanOutcome = ProposalOutcome;
            else if (IsSearch && batch.Proposal is ReadDecision) PlanOutcome = "guardMiss";

            return callback;
        }
    }

    private Callback? SettleBatch(Batch batch, ToolExecutionPipeline.ConfirmedNativeRead? receipt, bool mayReuse,
        NativeCheckEvidence? check)
    {
        int round = batch.Round;

        var recovery = _harness.Next(batch.Tools, Settled);

        var route = _harness.Next(recovery, Continue);

        if (route.Strategy == FallbackV1) return null;

        if (_harness.VerifiesBuild && route.Strategy == ConfirmedBuildV1)
            return AdvanceCheck(batch, mayReuse ? check : null);

        if (batch.Proposal is AuthoredPlan or PlanStep)
            PlanOutcome = receipt is null ? "unconfirmed" : "ineligible";

        Callback? ready = mayReuse && batch.Proposal?.Round == round ? batch.Proposal switch
        {
            AuthoredPlan plan when receipt is not null => Resolve(batch, plan, MetamagicPlan.RootId, plan.Root, receipt),
            PlanStep step when receipt is not null => Resolve(batch, step.Plan, step.NodeId, step.Expected, receipt),
            ReadDecision read when receipt is not null && receipt.ReceiptId != Guid.Empty
                && read.Predecessor.Matches(receipt.Evidence) => new(read, receipt.ReceiptId, receipt.Evidence.Input),
            BuildDecision build when check is not null && check.AllowsTest(build.Id, build.Snapshot)
                => new(build, check.Receipt, Build: check.Binding),
            _ => null,
        } : null;

        return _harness.Next(route, ready is null ? Abstain : Eligible).Strategy switch
        {
            LiteralReadV1 when ready?.Decision is ReadDecision => ready,
            LiteralTestV1 when ready?.Decision is BuildDecision => ready,
            _ => null,
        };
    }

    // One closed build plan. Both links reenter the normal pipeline and require a
    // distinct confirmed invocation. The actor alone can decide how to handle a miss.
    private Callback? AdvanceCheck(Batch batch, NativeCheckEvidence? check)
    {
        PlanOutcome = "guardMiss";

        if (check is not { CompleteOutput: true, Configuration: "release" }
            || check.Binding.Snapshot != selection.FixtureSnapshot) return null;

        Batch? next = null;

        BuildDecision decision;

        if (batch.Proposal is BuildDecision build && check.AllowsTest(build.Id, build.Snapshot))
        {
            decision = build;

            int round = batch.Round + 1;

            next = new(round, batch.Tools, new RequiredTest(round, check));
        }
        else if (batch.Proposal is RequiredTest targeted && check.AllowsVerification(targeted.Build))
        {
            decision = new(Guid.NewGuid(), batch.Round, check.Binding.Snapshot) { Verify = true };

            if (!selection.Reserve(decision.CallId)) return null;
        }
        else return null;

        PlanOutcome = null;

        var callback = new Callback(decision, check.Receipt, Build: check.Binding);

        Volatile.Write(ref _pending, new Reservation(callback, next));

        return callback;
    }

    internal Result<Proposal?> Decode(List<FunctionCallContent> calls, IReadOnlyList<ChatResponseUpdate> updates, int round)
    {
        var model = Interlocked.Exchange(ref _model, null);

        if (model is null || _batch is not null) return Invalid(0);

        var next = _harness.Next(model, calls.Count == 0 ? Answer : Calls);

        if (next.Strategy == CompleteV1) return Result<Proposal?>.Success(null);

        ProposalOutcome = _remainingReads is not null || model.Strategy == WizardV1 || RetireDeclaration ? "notOffered" : "absent";

        var proposal = DecodeBatch(model, next, calls, updates, round);

        if (proposal.IsFailure) ProposalOutcome = "rejected";
        else if (proposal.Value is not null) ProposalOutcome = "authored";

        if (proposal.IsSuccess) Volatile.Write(ref _batch, new Batch(round, next, proposal.Value));

        return proposal;
    }

    // Schema exposure includes discovery and mutation calls. Count a missing
    // sequence only on a reply that could have carried a literal read root.
    internal bool IsUnplannedCall(List<FunctionCallContent> calls, IReadOnlyList<ChatResponseUpdate> updates) =>
        ProposalOutcome == "absent" && calls.Count == 1
        && (!UsesSequence || TryDecodeLiteral(calls, updates, 0, out var root)
            && MetamagicPlan.ValidLiteral(new(root.RelativePath, root.StartLine, root.EndLine)));

    private Result<Proposal?> DecodeBatch(MetamagicNode model, MetamagicNode tools,
        List<FunctionCallContent> calls, IReadOnlyList<ChatResponseUpdate> updates, int round)
    {
        for (int i = 0; i < calls.Count; i++)
        {
            string id = calls[i].CallId;

            if (_harness.Manifest is { Scope: "reads" } or { UsesSequence: true } && (string.IsNullOrWhiteSpace(id)
                || id.StartsWith("metamagic_", StringComparison.Ordinal))) return Invalid(i);

            if (!string.IsNullOrEmpty(id) && !selection.Reserve(id)) return Invalid(i);
        }

        if (_remainingReads is not null) return DecodeIndependent(calls, updates);

        if (_harness.Manifest?.Scope == "reads" && calls.Count > 1) return Invalid(1);

        int index = calls.FindIndex(call => call.Arguments?.Keys.Any(key =>
            string.Equals(key, Control, StringComparison.OrdinalIgnoreCase)) == true);

        if (index < 0)
        {
            if (round == 0 && RequiresPrerequisite && LiteralPair is { } pair)
            {
                if (calls.Count != 1 || !TryDecodeLiteral(calls, updates, 0, out var first) || !first.Matches(pair.First))
                    return Invalid(0);

                calls[0] = first.CreateCall(calls[0].CallId);
            }

            return Result<Proposal?>.Success(null);
        }

        if (_conditionalRetired) return Invalid(index);

        ProposalOutcome = "inputUnavailable";

        FunctionCallContent call = calls[index];

        if (model.Strategy is WizardWithBuildProposalV1 or WizardWithBuildVerificationV2)
            return DecodeBuild(calls, call, updates, index, round);

        if ((model.Strategy != WizardWithReadProposalV1 && !_harness.UsesReadPlans)
            || calls.Count != 1 || call.Name != Read || !TryReadWireArguments(call, updates, out var bytes))
            return Invalid(index);

        try
        {
            using JsonDocument wire = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });

            JsonElement args = wire.RootElement;

            if (!HasFields(args, 4, "relativePath", "startLine", "endLine", Control)
                || !ReadArguments.TryRead(args, out var predecessor))
            {
                return Invalid(index);
            }

            JsonElement proposal = args.GetProperty(Control);

            if (_harness.UsesReadPlans)
                return DecodePlan(calls, index, round, predecessor, proposal);

            if (!HasFields(proposal, 3, "version", "when", "action")
                || !IsInteger(proposal.GetProperty("version"), out int version) || version != 1
                || !IsString(proposal.GetProperty("when"), "readRangeCompleted")
                || !HasFields(proposal.GetProperty("action"), 2, "tool", "arguments"))
            {
                return Invalid(index);
            }

            JsonElement action = proposal.GetProperty("action");

            if (!IsString(action.GetProperty("tool"), Read)
                || !HasFields(action.GetProperty("arguments"), 3, "relativePath", "startLine", "endLine")
                || !ReadArguments.TryRead(action.GetProperty("arguments"), out var successor))
            {
                return Invalid(index);
            }

            if (LiteralPair is { } pair && (!predecessor.Matches(pair.First) || !successor.Matches(pair.Second)))
                return Invalid(index);

            // Rebuild from the checked literal fields so neither the SDK raw tool call nor the
            // extension can survive into the native argument binding or a later provider request.
            calls[index] = predecessor.CreateCall(call.CallId);

            var recovery = _harness.Next(tools, Settled);

            if (_issued || _harness.Next(recovery, Continue).Strategy != ConfirmedRangeV1)
            {
                if (IsSearch) ProposalOutcome = _issued ? "retired" : "retained";

                return Result<Proposal?>.Success(null);
            }

            if (NativeReadFileInput.TryCapture(workspace, successor.RelativePath) is not { } input)
                return Result<Proposal?>.Success(null);

            _issued = true;

            var decision = new ReadDecision(Guid.NewGuid(), round, predecessor, successor, input);

            if (!selection.Reserve(decision.CallId)) return Invalid(index);

            return decision;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Invalid UTF-16 escapes may surface only during property lookup or GetString.
            return Invalid(index);
        }
    }

    private Result<Proposal?> DecodeBuild(List<FunctionCallContent> calls, FunctionCallContent call,
        IReadOnlyList<ChatResponseUpdate> updates, int index, int round)
    {
        if (calls.Count != 1 || call.Name != Check || !TryReadWireArguments(call, updates, out var bytes))
            return Invalid(index);

        try
        {
            using var wire = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });

            var args = wire.RootElement;

            if (!HasFields(args, 3, "profile", "options", Control)
                || !IsString(args.GetProperty("profile"), "dotnet-build")
                || !HasFields(args.GetProperty("options"), 1, "configuration")
                || !IsString(args.GetProperty("options").GetProperty("configuration"), "release")
                || !JsonElement.DeepEquals(_harness.VerifiesBuild ? VerifyProposal : BuildProposal, args.GetProperty(Control))
                || !IsInteger(args.GetProperty(Control).GetProperty("version"), out _)) return Invalid(index);

            calls[index] = CheckCall(call.CallId, "dotnet-build");

            if (_issued || NativeCheckObservation.Snapshot(workspace) is not { } snapshot
                || _harness.VerifiesBuild && snapshot != selection.FixtureSnapshot)
                return Result<Proposal?>.Success(null);

            _issued = true;

            BuildDecision decision = new(Guid.NewGuid(), round, snapshot);

            if (!selection.Reserve(decision.CallId)) return Invalid(index);

            return decision;
        }
        catch (JsonException)
        {
            return Invalid(index);
        }
    }

    // These are model-authored calls. Validate the entire response against the outstanding
    // literals before the first tool enters the normal per-call authorization and receipt path.
    private Result<Proposal?> DecodeIndependent(List<FunctionCallContent> calls, IReadOnlyList<ChatResponseUpdate> updates)
    {
        var remaining = new HashSet<MetamagicLiteral>(_remainingReads!);

        if (calls.Count > remaining.Count) return Invalid(0);

        for (int index = 0; index < calls.Count; index++)
        {
            if (!TryDecodeLiteral(calls, updates, index, out var read)
                || !remaining.Remove(new(read.RelativePath, read.StartLine, read.EndLine))) return Invalid(index);

            calls[index] = read.CreateCall(calls[index].CallId);
        }

        _remainingReads = remaining;

        return Result<Proposal?>.Success(null);
    }

    private static bool TryDecodeLiteral(List<FunctionCallContent> calls, IReadOnlyList<ChatResponseUpdate> updates,
        int index, out ReadArguments read)
    {
        read = default;

        var call = calls[index];

        if (call.Name != Read || !TryReadWireArguments(call, updates, out var bytes, index, calls.Count)) return false;

        try
        {
            using var wire = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2, AllowDuplicateProperties = false });

            var args = wire.RootElement;

            return HasFields(args, 3, "relativePath", "startLine", "endLine") && ReadArguments.TryRead(args, out read);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool TryReadWireArguments(FunctionCallContent call, IReadOnlyList<ChatResponseUpdate> updates,
        out ReadOnlyMemory<byte> bytes, int index = 0, int count = 1)
    {
        bytes = default;

        if (call.RawRepresentation is ChatToolCall raw)
        {
            if (raw.Id != call.CallId || raw.FunctionName != call.Name) return false;

            bytes = raw.FunctionArguments.ToMemory();

            return bytes.Length is > 0 and <= MaxProposalBytes;
        }

        ArrayBufferWriter<byte> assembled = new();

        // Raw fragments preserve duplicate keys until validation, unlike SDK argument dictionaries.
        foreach (ChatResponseUpdate update in updates)
        {
            if (update.RawRepresentation is not StreamingChatCompletionUpdate chunk) continue;

            foreach (StreamingChatToolCallUpdate fragment in chunk.ToolCallUpdates)
            {
                if (fragment.Index < 0 || fragment.Index >= count) return false;

                if (fragment.Index != index) continue;

                if (fragment.ToolCallId is { Length: > 0 } id && id != call.CallId
                    || fragment.FunctionName is { Length: > 0 } name && name != call.Name) return false;

                if (fragment.FunctionArgumentsUpdate is not { } arguments) continue;

                ReadOnlySpan<byte> part = arguments.ToMemory().Span;

                if (part.Length > MaxProposalBytes - assembled.WrittenCount) return false;

                assembled.Write(part);
            }
        }

        bytes = assembled.WrittenMemory;

        return bytes.Length > 0;
    }

    private static bool HasFields(JsonElement item, int count, params string[] names)
        => item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Count() == count
            && names.All(name => item.TryGetProperty(name, out _));

    private static bool IsInteger(JsonElement item, out int value)
    {
        value = default;

        return item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out value);
    }

    private static bool IsString(JsonElement item, string value)
        => item.ValueKind == JsonValueKind.String && item.ValueEquals(value);

    private static Result<Proposal?> Invalid(int index)
        => new Error(ErrorCodes.Hub.ProviderToolCallInvalid, "The provider's deferred action proposal was invalid.")
        {
            FailureEvidence = new(TurnFailurePhase.ToolArguments, TurnEffectState.NotDispatched,
                TurnRecoveryAction.CorrectArguments, index),
        };

    internal readonly record struct ReadArguments(string RelativePath, int StartLine, int EndLine)
    {
        internal bool Matches(MetamagicLiteral literal) =>
            RelativePath == literal.RelativePath && StartLine == literal.StartLine && EndLine == literal.EndLine;

        internal bool Matches(NativeReadFileEvidence evidence) =>
            evidence.VerifiedLastLine is null && MatchesRequest(evidence);

        internal bool MatchesRequest(NativeReadFileEvidence evidence) =>
            evidence.Input.RelativePath == RelativePath && evidence.StartLine == StartLine && evidence.EndLine == EndLine;

        internal static bool TryRead(JsonElement args, out ReadArguments read)
        {
            read = default;

            JsonElement path = args.GetProperty("relativePath");

            if (path.ValueKind != JsonValueKind.String || path.GetString() is not { Length: > 0 } relative
                || string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('\0')
                || !IsInteger(args.GetProperty("startLine"), out int start) || start < 1
                || start > McpSecurityLimits.ReadFileChunkMaxStartLine
                || !IsInteger(args.GetProperty("endLine"), out int end) || end < start
                || end - start >= McpSecurityLimits.ReadFileChunkMaxLinesPerRequest)
            {
                return false;
            }

            read = new(relative, start, end);

            return true;
        }

        internal FunctionCallContent CreateCall(string id) => new(id, Read, new Dictionary<string, object?>
        {
            ["relativePath"] = RelativePath,
            ["startLine"] = StartLine,
            ["endLine"] = EndLine,
        });
    }

    private sealed class CheckDeclaration(McpBridgeTool native, bool verify) : AIFunctionDeclaration
    {
        public override string Name => native.Name;

        public override string Description => native.Description +
            (verify
                ? " On one Release build of CheckedTests.csproj, optionally declare the exact v2 Release test and conditional Debug verification."
                : " On the sole dotnet-build call for CheckedTests.csproj in release, optionally declare the exact conditional dotnet-test in metamagic.");

        public override JsonElement JsonSchema { get; } = Extend(native.JsonSchema, verify);

        private static JsonElement Extend(JsonElement schema, bool verify)
        {
            var tree = System.Text.Json.Nodes.JsonNode.Parse(schema.GetRawText())!.AsObject();

            tree["properties"]![Control] = new System.Text.Json.Nodes.JsonObject
            {
                ["type"] = "object",
                ["const"] = System.Text.Json.Nodes.JsonNode.Parse(verify ? VerifyControl : BuildControl),
            };

            using var extended = JsonDocument.Parse(tree.ToJsonString());

            return extended.RootElement.Clone();
        }
    }

    private sealed class ResponseDeclaration(McpBridgeTool native) : AIFunctionDeclaration
    {
        public override string Name => native.Name;

        public override string Description => native.Description + MetamagicManifest.ResponseInstruction;

        public override JsonElement JsonSchema => native.JsonSchema;
    }

    private sealed class ReadDeclaration(McpBridgeTool native, string hint, MetamagicManifest? manifest) : AIFunctionDeclaration
    {
        public override string Name => native.Name;

        public override string Description => native.Description + (manifest?.Prompt == "paired" ? MetamagicManifest.PairedInstruction
            : manifest?.UsesLiteralPair == true ? MetamagicManifest.LiteralInstruction
            : " For a conditional second read, include the exact deferred read in metamagic on the prerequisite call. Output only one tool call. If you receive the prerequisite result alone, request the second read only if the prerequisite succeeded." + hint);

        public override JsonElement JsonSchema { get; } = Extend(native.JsonSchema, manifest?.UsesLiteralPair == true);

        private static JsonElement Extend(JsonElement schema, bool literal)
        {
            using JsonDocument control = JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": {
                    "version": { "type": "integer", "enum": [1] },
                    "when": { "type": "string", "enum": ["readRangeCompleted"] },
                    "action": {
                      "type": "object",
                      "properties": {
                        "tool": { "type": "string", "enum": ["read_file"] },
                        "arguments": {}
                      },
                      "required": ["tool", "arguments"],
                      "additionalProperties": false
                    }
                  },
                  "required": ["version", "when", "action"],
                  "additionalProperties": false
                }
                """);

            // Inline the original native schema in the successor, keeping the extension out of it.
            var tree = System.Text.Json.Nodes.JsonNode.Parse(schema.GetRawText())!.AsObject();

            var extension = System.Text.Json.Nodes.JsonNode.Parse(control.RootElement.GetRawText())!.AsObject();

            var successor = tree.DeepClone();

            if (literal)
            {
                // Continuation is a native paging token. A deferred read accepts only a closed literal range.
                var properties = successor["properties"]!.AsObject();

                foreach (var key in properties.Select(p => p.Key).ToArray())
                    if (key is not ("relativePath" or "startLine" or "endLine")) properties.Remove(key);

                extension["description"] = "Include on the first call for a known second read gated only by first-read success.";
            }

            extension["properties"]!["action"]!["properties"]!["arguments"] = successor;

            tree["properties"]!.AsObject().Add(Control, extension);

            using JsonDocument extended = JsonDocument.Parse(tree.ToJsonString());

            return extended.RootElement.Clone();
        }
    }
}
