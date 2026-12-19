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
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Security;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicOutcome;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicStrategy;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Work owns the immutable selection and duplicate fence. It never holds an executable proposal.</summary>
internal sealed class MetamagicSelection(MetamagicHarness harness, string workspace, bool observeChecks = false,
    MetamagicBinding? binding = null, Func<CancellationToken, Task<bool>>? recheck = null, byte[]? witnessKey = null)
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    internal byte[] WitnessKey { get; } = witnessKey ?? RandomNumberGenerator.GetBytes(32);

    internal MetamagicHarness Harness { get; } = harness;

    internal string Workspace { get; } = workspace;

    internal bool ObserveChecks { get; } = observeChecks;

    internal async Task<bool> IsValidAsync(ChatClientLease lease, LocalRuntimeInspector? inspector,
        ArcanumSettings settings, CancellationToken ct)
    {
        if (binding is null) return true;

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

    internal bool Compatible(ChatOptions options, string root) =>
        binding is null || (MetamagicVerifier.Hash(root) == binding.Workspace
            && string.Equals(PromptCachePlanner.ComputeToolSchemaDigest(options.Tools), binding.Tools, StringComparison.OrdinalIgnoreCase));

    internal Func<CancellationToken, Task<bool>>? CheckAuthority => recheck;

    internal bool Reserve(string callId)
    {
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callId)));

        lock (_seen)
        {
            return _seen.Add(digest);
        }
    }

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
            "context" => MetamagicHarness.Context,
            "retained" => MetamagicHarness.Retained,
            "guarded" => MetamagicHarness.Guarded,
            "plan-v2" => MetamagicHarness.ReadPlan,
            "chain-v2" => MetamagicHarness.ReadChain,
            "combined" => MetamagicHarness.Combined,
            _ => null,
        };

        // Only the isolated Testing owner shares the key with its independent transport observer.
        string? key = configuration["ARCANUM_METAMAGIC_WITNESS_KEY"];

        return harness is null ? null : new(harness, root, mode is "build-serial" or "build-test",
            witnessKey: key is { Length: 64 } && key.All(char.IsAsciiHexDigit) ? Convert.FromHexString(key) : null);
    }
}

/// <summary>One interpreter per eligible lease and tool negotiation, including compatibility restarts.</summary>
internal sealed partial class MetamagicAttempt(McpBridgeTool nativeTool, string workspace, MetamagicSelection selection,
    Func<bool>? bindingCurrent = null)
{
    private const string Control = "metamagic";

    private const string Read = "read_file";

    private const string Check = "workspace_check";

    private const string BuildControl = """
        {"version":1,"when":"buildSucceeded","target":"CheckedTests.csproj","action":{
          "tool":"workspace_check","arguments":{"profile":"dotnet-test","options":{"configuration":"release"}}}}
        """;

    private static readonly JsonElement BuildProposal = JsonElement.Parse(BuildControl);

    private static readonly JsonElement ReleaseOptions = JsonElement.Parse("""{"configuration":"release"}""");

    private static FunctionCallContent CheckCall(string id, string profile) => new(id, Check, new Dictionary<string, object?>
    {
        ["profile"] = profile,
        // Preserve an object through both the journal writer and MEAI payload fingerprint.
        ["options"] = ReleaseOptions,
    });

    private const int MaxProposalBytes = MetamagicPlan.MaxControlBytes;

    private readonly MetamagicHarness _harness = selection.Harness;

    private sealed record Batch(int Round, MetamagicNode Tools, Proposal? Proposal);

    internal abstract record Proposal(int Round);

    private MetamagicNode? _model;

    private readonly Lock _settlement = new();

    private Batch? _batch;

    private bool _issued;

    internal string Revision => _harness.Digest;

    internal bool PlanBudgetSpent => _authors >= MaxAuthors || _plannedReads > MaxPlannedReads - 2;

    internal Func<CancellationToken, Task<bool>>? CheckAuthority =>
        bindingCurrent is null ? selection.CheckAuthority : CheckPlanAuthorityAsync;

    private async Task<bool> CheckPlanAuthorityAsync(CancellationToken token)
    {
        if (selection.CheckAuthority is { } check && !await check(token).ConfigureAwait(false)) return false;

        return bindingCurrent?.Invoke() == true;
    }

    internal string FallbackReason => _harness.Next(_harness.Entry, Prepared).Strategy == WizardV1
        ? "notOffered" : _issued ? "consumed" : _harness == MetamagicHarness.Retained ? "retained" : "noPlan";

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
        internal override FunctionCallContent CreateCall() => CheckCall(CallId, "dotnet-test");
    }

    internal sealed record Callback(Decision Decision, Guid PredecessorReceipt,
        NativeReadFileInput? Prerequisite = null, NativeCheckBinding? Build = null)
    {
        internal IReadOnlyList<NativeReadFileInput> Ancestors { get; init; } = [];
    }

    internal bool TryConsume(Callback callback)
    {
        if (_harness.UsesReadPlans != (callback.Decision is ReadDecision { PlanFingerprint: not null })) return false;

        if (!_harness.UsesReadPlans) return InputsCurrent(callback);

        // Never hold the transition lock across filesystem or live authority checks.
        var reservation = Volatile.Read(ref _pending);

        if (!ReferenceEquals(reservation?.Action, callback)) return false;

        bool current = bindingCurrent?.Invoke() != false && InputsCurrent(callback);

        lock (_settlement)
        {
            if (!ReferenceEquals(_pending, reservation)) return false;

            _pending = null;

            if (current) _batch = reservation.Next;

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
            DecisionId = (proposal as BuildDecision)?.Id ?? Guid.Empty,
        };
    }

    internal static MetamagicAttempt? TryCreate(
        MetamagicSelection? selection, ChatClientLease lease, ChatOptions options,
        ToolExecutionPipeline.TurnContext context, bool ordinaryNativeWork)
    {
        if (selection is null || !lease.UsesOpenAiChatAdapter
            || !ordinaryNativeWork || context.ClaimLease is null
            || context.CampaignId is not null || context.SanctumEnabled || context.SanctumPolicyUnreadable
            || context.Invocation?.Surface is not ArcanumExecutionSurface.SessionBackedOperatorTurn
            || context.WorkspaceRoot is not { } root
            || lease.Provider.Type != AiProviderKind.OpenAICompatible
            || !Uri.TryCreate(lease.Provider.Endpoint, UriKind.Absolute, out Uri? endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttp
            || !IPAddress.TryParse(endpoint.IdnHost, out IPAddress? address) || !IPAddress.IsLoopback(address)
            || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0
            || endpoint.AbsolutePath.TrimEnd('/') != "/v1")
        {
            return null;
        }

        McpBridgeTool? native = ToolExecutionPipeline.ResolveRegisteredFunction(options, selection.ObserveChecks ? Check : Read) as McpBridgeTool;

        if (native is null || !(selection.ObserveChecks ? native.OwnsWorkspaceCheckResult : native.OwnsNativeReadFile)
            || !WorkspacePathPolicy.TryCanonicalize(root, out string? canonicalRoot, out bool exists) || !exists
            || !WorkspacePathPolicy.TryCanonicalize(selection.Workspace, out string? canonicalFixture, out bool fixtureExists) || !fixtureExists
            || !string.Equals(canonicalRoot, canonicalFixture, StringComparison.Ordinal)
            || !selection.Compatible(options, canonicalRoot!))
        {
            return null;
        }

        if (!selection.Harness.UsesReadPlans) return new(native, canonicalRoot!, selection);

        var owner = InferenceWorkAttempt.Current;

        if (owner is null || !ReferenceEquals(owner.Work.Metamagic, selection)) return null;

        // One interpreter per actual lease. Do not transfer a proposal to a new Work,
        // retry, tool negotiation or policy, even if the provider/model names coincide.
        string endpointName = lease.Provider.Endpoint;

        string tools = PromptCachePlanner.ComputeToolSchemaDigest(options.Tools);

        bool Current() => ReferenceEquals(owner, InferenceWorkAttempt.Current)
            && ReferenceEquals(owner.Work.Metamagic, selection) && !owner.WasSteered
            && !owner.Work.StopToken.IsCancellationRequested && !owner.Token.IsCancellationRequested
            && !context.ProtectedContent && lease.Provider.Endpoint == endpointName
            && ReferenceEquals(native, ToolExecutionPipeline.ResolveRegisteredFunction(options, Read))
            && tools == PromptCachePlanner.ComputeToolSchemaDigest(options.Tools);

        return Current() ? new(native, canonicalRoot!, selection, Current) : null;
    }

    internal ChatOptions DescribeToProvider(ChatOptions nativeOptions)
    {
        if (PlanBudgetSpent || _harness.Next(_harness.Entry, Prepared).Strategy == WizardV1) return nativeOptions;

        ChatOptions provider = nativeOptions.Clone();

        provider.Tools = nativeOptions.Tools!.Select(tool =>
            !ReferenceEquals(tool, nativeTool) ? tool
                : selection.ObserveChecks ? new CheckDeclaration(nativeTool)
                : _harness.UsesReadPlans ? new PlanDeclaration(nativeTool, _harness.RepeatsReads)
                : new ReadDeclaration(nativeTool)).ToList();

        return provider;
    }

    internal void Prepare(ContextMaterializationLedger ledger, int toolRounds)
    {
        // Any new provider pass, including a cache retry, retires the entire prior plan.
        if (toolRounds > 0 && _harness.Entry.Strategy == CompactWorkspaceV1) ledger.CompactOptionalWorkspace();

        if (_harness.UsesReadPlans)
        {
            lock (_settlement)
            {
                _batch = null;

                _pending = null;

                PlanOutcome = null;
            }
        }

        _model = _harness.Next(_harness.Entry, Prepared);
    }

    internal Callback? Settle(int round, ToolExecutionPipeline.ConfirmedNativeRead? receipt, bool mayReuse,
        NativeCheckEvidence? check = null)
    {
        lock (_settlement)
        {
            if (_batch is not { } batch || batch.Round != round) return null;

            _batch = null;

            return SettleBatch(batch, receipt, mayReuse, check);
        }
    }

    private Callback? SettleBatch(Batch batch, ToolExecutionPipeline.ConfirmedNativeRead? receipt, bool mayReuse,
        NativeCheckEvidence? check)
    {
        int round = batch.Round;

        var recovery = _harness.Next(batch.Tools, Settled);

        var route = _harness.Next(recovery, Continue);

        if (route.Strategy == FallbackV1) return null;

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

    internal Result<Proposal?> Decode(List<FunctionCallContent> calls, IReadOnlyList<ChatResponseUpdate> updates, int round)
    {
        var model = Interlocked.Exchange(ref _model, null);

        if (model is null || _batch is not null) return Invalid(0);

        var next = _harness.Next(model, calls.Count == 0 ? Answer : Calls);

        if (next.Strategy == CompleteV1) return Result<Proposal?>.Success(null);

        var proposal = DecodeBatch(model, next, calls, updates, round);

        if (proposal.IsSuccess) Volatile.Write(ref _batch, new Batch(round, next, proposal.Value));

        return proposal;
    }

    private Result<Proposal?> DecodeBatch(MetamagicNode model, MetamagicNode tools,
        List<FunctionCallContent> calls, IReadOnlyList<ChatResponseUpdate> updates, int round)
    {
        for (int i = 0; i < calls.Count; i++)
        {
            if (calls[i].CallId is { Length: > 0 } id && !selection.Reserve(id)) return Invalid(i);
        }

        int index = calls.FindIndex(call => call.Arguments?.Keys.Any(key =>
            string.Equals(key, Control, StringComparison.OrdinalIgnoreCase)) == true);

        if (index < 0) return Result<Proposal?>.Success(null);

        FunctionCallContent call = calls[index];

        if (model.Strategy == WizardWithBuildProposalV1)
            return DecodeBuild(calls, call, updates, index, round);

        if (model.Strategy is not (WizardWithReadProposalV1 or WizardWithReadPlanV2 or WizardWithReadChainV2)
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

            // Rebuild from the checked literal fields so neither the SDK raw tool call nor the
            // extension can survive into the native argument binding or a later provider request.
            calls[index] = predecessor.CreateCall(call.CallId);

            var recovery = _harness.Next(tools, Settled);

            if (_issued || _harness.Next(recovery, Continue).Strategy != ConfirmedRangeV1
                || NativeReadFileInput.TryCapture(workspace, successor.RelativePath) is not { } input)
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
                || !JsonElement.DeepEquals(BuildProposal, args.GetProperty(Control))
                || !IsInteger(args.GetProperty(Control).GetProperty("version"), out _)) return Invalid(index);

            calls[index] = CheckCall(call.CallId, "dotnet-build");

            if (_issued || NativeCheckObservation.Snapshot(workspace) is not { } snapshot)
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

    private static bool TryReadWireArguments(FunctionCallContent call, IReadOnlyList<ChatResponseUpdate> updates,
        out ReadOnlyMemory<byte> bytes)
    {
        bytes = default;

        if (call.RawRepresentation is ChatToolCall raw)
        {
            if (raw.Id != call.CallId || raw.FunctionName != call.Name) return false;

            bytes = raw.FunctionArguments.ToMemory();

            return bytes.Length is > 0 and <= MaxProposalBytes;
        }

        ArrayBufferWriter<byte> assembled = new();

        // The extension is only allowed in a response containing one actionable call.
        // Raw fragments preserve duplicate keys until validation, unlike SDK argument dictionaries.
        foreach (ChatResponseUpdate update in updates)
        {
            if (update.RawRepresentation is not StreamingChatCompletionUpdate chunk) continue;

            foreach (StreamingChatToolCallUpdate fragment in chunk.ToolCallUpdates)
            {
                if (fragment.Index != 0 || fragment.ToolCallId is { Length: > 0 } id && id != call.CallId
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
        internal bool Matches(NativeReadFileEvidence evidence) =>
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

    private sealed class CheckDeclaration(McpBridgeTool native) : AIFunctionDeclaration
    {
        public override string Name => native.Name;

        public override string Description => native.Description +
            " On the sole dotnet-build call for CheckedTests.csproj in release, optionally declare the exact conditional dotnet-test in metamagic.";

        public override JsonElement JsonSchema { get; } = Extend(native.JsonSchema);

        private static JsonElement Extend(JsonElement schema)
        {
            var tree = System.Text.Json.Nodes.JsonNode.Parse(schema.GetRawText())!.AsObject();

            tree["properties"]![Control] = new System.Text.Json.Nodes.JsonObject
            {
                ["type"] = "object",
                ["const"] = System.Text.Json.Nodes.JsonNode.Parse(BuildControl),
            };

            using var extended = JsonDocument.Parse(tree.ToJsonString());

            return extended.RootElement.Clone();
        }
    }

    private sealed class ReadDeclaration(McpBridgeTool native) : AIFunctionDeclaration
    {
        public override string Name => native.Name;

        public override string Description => native.Description + " For a conditional second read, include the exact deferred read in metamagic on the prerequisite call. Output only one tool call. If you receive the prerequisite result alone, request the second read only if the prerequisite succeeded.";

        public override JsonElement JsonSchema { get; } = Extend(native.JsonSchema);

        private static JsonElement Extend(JsonElement schema)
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

            extension["properties"]!["action"]!["properties"]!["arguments"] = tree.DeepClone();

            tree["properties"]!.AsObject().Add(Control, extension);

            using JsonDocument extended = JsonDocument.Parse(tree.ToJsonString());

            return extended.RootElement.Clone();
        }
    }
}
