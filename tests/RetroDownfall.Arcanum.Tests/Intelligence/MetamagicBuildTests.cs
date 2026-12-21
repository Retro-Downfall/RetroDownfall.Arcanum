using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Tests.Support;
using Microsoft.Extensions.Configuration;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.ProcessExecution;
using RetroDownfall.Arcanum.Infrastructure.Workspaces.CodingTools;
using RetroDownfall.Arcanum.Core.Sanctum;
using System.Text.Json;
using RetroDownfall.Arcanum.Api.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Intelligence.Models;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class MetamagicBuildTests
{
    [Theory]
    [InlineData("build-test", "ConfirmedBuildV1")]
    [InlineData("build-serial", "FallbackV1")]
    public void Work_selects_a_distinct_build_program_without_changing_the_read_contract(string mode, string route)
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection().Build();

        config["ARCANUM_TEST_IN_MEMORY_CREDENTIALS"] = "1";

        config["ASPNETCORE_ENVIRONMENT"] = "Testing";

        config["ARCANUM_METAMAGIC_QUALIFICATION"] = mode;

        config["ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE"] = Path.GetTempPath();

        var selection = MetamagicSelection.Capture(config, new PingRequest("test", SessionId: Guid.NewGuid()));

        Assert.NotNull(selection);

        var program = selection.Harness;

        Assert.NotEqual(MetamagicHarness.Guarded.Digest, program.Digest);

        Assert.Equal(program.Digest, MetamagicHarness.Decode(program.Encode()).Value.Digest);

        Assert.Equal(route, program.Next(program.Definition.Nodes.Single(node => node.Id == "recovery"),
            MetamagicOutcome.Continue).Strategy.ToString());
    }

    [Theory]
    [InlineData("nonzero")]
    [InlineData("missing-exit")]
    [InlineData("missing-status")]
    [InlineData("incomplete")]
    [InlineData("cancelled")]
    [InlineData("wrong-receipt")]
    [InlineData("wrong-decision")]
    [InlineData("lost-ack")]
    [InlineData("replay")]
    [InlineData("wrong-snapshot")]
    [InlineData("spoofed")]
    [InlineData("wrong-profile")]
    [InlineData("compacted")]
    public void Only_explicit_process_evidence_can_authorize_the_test(string scenario)
    {
        Guid receipt = Guid.NewGuid();

        var run = new CappedChildProcessRunResult
        {
            Outcome = scenario == "cancelled" ? CappedChildProcessOutcome.Canceled : CappedChildProcessOutcome.Completed,
            ExitCode = scenario == "nonzero" ? 1 : 0,
            ObservedCompletion = scenario is not ("incomplete" or "spoofed"),
        };

        var result = new WorkspaceCheckToolResultEnvelope
        {
            ProfileId = scenario == "wrong-profile" ? "custom" : "dotnet-build",
            Status = scenario == "missing-status" ? "" : "ok",
            ExitCode = scenario == "missing-exit" ? null : run.ExitCode,
            StandardOutput = "Build succeeded.",
            Truncated = scenario == "compacted",
            SelectedSdkVersion = "11.0.101",
        };

        Guid decision = Guid.NewGuid();

        var owner = new NativeCheckObservation("source", null) { Receipt = receipt, DecisionId = decision };

        owner.Complete(Binding(), Guid.NewGuid(), run, result, "none");

        var observed = owner.Confirm(scenario == "wrong-receipt" ? Guid.NewGuid() : receipt,
            scenario != "lost-ack", scenario == "replay");

        Assert.Null(owner.Confirm(receipt, true, false));

        bool accepted = observed?.AllowsTest(scenario == "wrong-decision" ? Guid.NewGuid() : decision,
            scenario == "wrong-snapshot" ? "other" : "source") == true;

        Assert.Equal(scenario == "compacted", accepted);
    }

    [Fact]
    public void Launch_binding_includes_restore_sdk_and_policy_and_is_single_use()
    {
        var expected = Binding();

        foreach (var changed in new[]
        {
            expected with { Snapshot = "source2" },
            expected with { Restore = "new-lock" },
            expected with { Sdk = expected.Sdk with { Version = "11.0.102" } },
            expected with { Policy = "revoked" },
            expected with { Limits = new(MaxProcessCount: 1) },
            expected with { Host = expected.Host with { CanonicalPath = "/other" } },
            expected with { Packages = new("/other", default) },
            expected with { Chain = expected.Chain with { Shell = new("/other", default, 0, 0) } },
        })
        {
            Assert.False(new NativeCheckObservation("source", expected).Admit(changed, true, true, default));
        }

        Assert.False(new NativeCheckObservation("source", expected).Admit(expected, false, true, default));

        Assert.False(new NativeCheckObservation("source", expected).Admit(expected, true, false, default));

        Assert.False(new NativeCheckObservation("source", expected).Admit(expected, true, true, new CancellationToken(true)));

        var one = new NativeCheckObservation("source", expected);

        Assert.True(one.Admit(expected, true, true, default));

        Assert.False(one.Admit(expected, true, true, default));
    }

    [Theory]
    [InlineData("1", "1.0")]
    [InlineData("1", "2")]
    [InlineData("release", "debug")]
    [InlineData("dotnet-build", "custom")]
    [InlineData("dotnet-test", "dotnet-build")]
    [InlineData("CheckedTests.csproj", "../CheckedTests.csproj")]
    [InlineData("buildSucceeded", "always")]
    [InlineData("workspace_check", "run_command")]
    [InlineData("version", "version\":1,\"version")]
    [InlineData("version", "extra\":true,\"version")]
    [InlineData("batch", "")]
    public async Task Invalid_build_declarations_never_schedule_a_test(string before, string after)
    {
        await using ScriptedMcpClient client = new(1);

        using var schema = JsonDocument.Parse("{}");

        McpBridgeTool check = new("workspace_check", "check", schema.RootElement, client, 4096);

        var selection = new MetamagicSelection(MetamagicHarness.BuildTest, Path.GetTempPath(), observeChecks: true);

        MetamagicAttempt attempt = new(check, selection.Workspace, selection);

        attempt.Prepare(new ContextMaterializationLedger(null, new(4, 4, 4096, 4096)), 0);

        const string valid = """
            {"profile":"dotnet-build","options":{"configuration":"release"},"metamagic":{
              "version":1,"when":"buildSucceeded","target":"CheckedTests.csproj","action":{
                "tool":"workspace_check","arguments":{"profile":"dotnet-test","options":{"configuration":"release"}}}}}
            """;

        FunctionCallContent call = new("build", "workspace_check", new Dictionary<string, object?> { ["metamagic"] = true })
        {
            RawRepresentation = OpenAI.Chat.ChatToolCall.CreateFunctionToolCall("build", "workspace_check",
                BinaryData.FromString(valid.Replace(before, after, StringComparison.Ordinal))),
        };

        List<FunctionCallContent> calls = [call];

        if (before == "batch") calls.Add(new("other", "workspace_check"));

        Assert.True(attempt.Decode(calls, [], 0).IsFailure);

        Assert.Null(attempt.Settle(0, null, true));
    }

    [Fact]
    public void Deferred_test_keeps_the_literal_options_object_in_the_journal()
    {
        var decision = new MetamagicAttempt.BuildDecision(Guid.NewGuid(), 0, "snapshot");

        using var saved = JsonDocument.Parse(ToolExecutionPipeline.SerializeToolArgumentsForGrimoire(decision.CreateCall()));

        Assert.Equal("dotnet-test", saved.RootElement.GetProperty("profile").GetString());

        Assert.Equal(JsonValueKind.Object, saved.RootElement.GetProperty("options").ValueKind);

        Assert.Equal("release", saved.RootElement.GetProperty("options").GetProperty("configuration").GetString());

        Assert.False(saved.RootElement.TryGetProperty("metamagic", out _));
    }

    [Fact]
    public void The_build_guard_and_callback_cannot_be_mixed_with_read_contracts()
    {
        var graph = MetamagicHarness.BuildTest.Definition;

        foreach (var (id, strategy) in new[]
        {
            ("model", MetamagicStrategy.WizardWithReadProposalV1),
            ("guard", MetamagicStrategy.ConfirmedRangeV1),
            ("callback", MetamagicStrategy.LiteralReadV1),
        })
        {
            var node = graph.Nodes.Single(n => n.Id == id);

            Assert.True(MetamagicHarness.Compile(graph with
            {
                Nodes = graph.Nodes.Replace(node, node with { Strategy = strategy }),
            }).IsFailure);
        }
    }

    [Theory]
    [InlineData("pass")]
    [InlineData("failed")]
    [InlineData("skip")]
    [InlineData("zero")]
    [InlineData("partial")]
    [InlineData("missing")]
    [InlineData("wrong-case")]
    [InlineData("reused-run")]
    [InlineData("reused-receipt")]
    [InlineData("other-input")]
    [InlineData("other-config")]
    [InlineData("other-decision")]
    public void Only_the_complete_targeted_test_can_release_independent_verification(string scenario)
    {
        Guid decision = Guid.NewGuid();

        var build = new NativeCheckEvidence(Guid.NewGuid(), Binding(), Guid.NewGuid(), "dotnet-build", "ok", 0,
            0, 0, 0, 0, "none") { DecisionId = decision, CompleteOutput = true };

        var result = new WorkspaceCheckToolResultEnvelope
        {
            ProfileId = "dotnet-test",
            SelectedSdkVersion = build.Binding.Sdk.Version,
            Status = "ok",
            ExitCode = 0,
            StandardOutput = "All tests passed.",
            TotalTestCount = scenario == "zero" ? 0 : 1,
            PassedTestCount = scenario is "failed" or "skip" or "zero" ? 0 : 1,
            FailedTestCount = scenario == "failed" ? 1 : 0,
            SkippedTestCount = scenario == "missing" ? null : scenario == "skip" ? 1 : 0,
            Truncated = scenario == "partial",
        };

        NativeCheckObservation owner = new("source", build.Binding)
        {
            Receipt = scenario == "reused-receipt" ? build.Receipt : Guid.NewGuid(),
            DecisionId = scenario == "other-decision" ? Guid.NewGuid() : decision,
            Configuration = scenario == "other-config" ? "debug" : "release",
        };

        var run = new CappedChildProcessRunResult { Outcome = CappedChildProcessOutcome.Completed, ObservedCompletion = true };

        owner.Complete(scenario == "other-input" ? build.Binding with { Restore = "other" } : build.Binding,
            scenario == "reused-run" ? build.Run : Guid.NewGuid(), run, result,
            MetamagicVerifier.Hash(scenario == "wrong-case" ? "Other.Required|Passed" : "CheckedTest.Required|Passed"));

        var test = Assert.IsType<NativeCheckEvidence>(owner.Confirm(owner.Receipt, true, false));

        Assert.Equal(scenario == "pass", test.AllowsVerification(build));

        Assert.Null(owner.Confirm(owner.Receipt, true, false));
    }

    [Fact]
    public void Verification_selection_requires_an_isolated_owner_pin_and_non_forwarded_session()
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection().Build();

        config["ARCANUM_TEST_IN_MEMORY_CREDENTIALS"] = "1";

        config["ASPNETCORE_ENVIRONMENT"] = "Testing";

        config["ARCANUM_METAMAGIC_QUALIFICATION"] = "build-verify";

        config["ARCANUM_METAMAGIC_QUALIFICATION_WORKSPACE"] = Path.GetTempPath();

        var request = new PingRequest("test", SessionId: Guid.NewGuid());

        foreach (var invalid in new[] { null, "", "garbage", new string('g', 64) })
        {
            config["ARCANUM_METAMAGIC_FIXTURE_SNAPSHOT"] = invalid;

            Assert.Null(MetamagicSelection.Capture(config, request));
        }

        config["ARCANUM_METAMAGIC_FIXTURE_SNAPSHOT"] = new string('a', 64);

        var selection = Assert.IsType<MetamagicSelection>(MetamagicSelection.Capture(config, request));

        Assert.True(selection.Harness.VerifiesBuild);

        Assert.Equal("d561c1867a5c946390aae35e15de88ee42a04c6221cb29f4a8d8f84425f9524c", selection.Harness.Digest);

        Assert.Equal(selection.Harness.Digest, MetamagicHarness.Decode(selection.Harness.Encode()).Value.Digest);

        Assert.Null(MetamagicSelection.Capture(config, request with { ForwardClientTools = true }));

        Assert.Null(MetamagicSelection.Capture(config, request with { SessionId = null }));

        config["ASPNETCORE_ENVIRONMENT"] = "Production";

        Assert.Null(MetamagicSelection.Capture(config, request));
    }

    [Theory]
    [InlineData("debug", "release")]
    [InlineData("requiredTestPassed", "exitZero")]
    [InlineData("workspace_check", "external")]
    [InlineData("CheckedTests.csproj", "Other.csproj")]
    [InlineData("version", "arbitrary")]
    [InlineData("dotnet-test", "dotnet-lint")]
    public async Task Only_the_exact_verification_contract_can_be_authored(string field, string replacement)
    {
        await using ScriptedMcpClient client = new(1);

        using var schema = JsonDocument.Parse("""{"type":"object","properties":{}}""");

        McpBridgeTool tool = new("workspace_check", "check", schema.RootElement, client, 4096);

        var attempt = new MetamagicAttempt(tool, Path.GetTempPath(),
            new(MetamagicHarness.BuildVerify, Path.GetTempPath(), observeChecks: true));

        var declaration = Assert.IsAssignableFrom<AIFunctionDeclaration>(
            Assert.Single(attempt.DescribeToProvider(new() { Tools = [tool] }).Tools!));

        var proposal = declaration.JsonSchema.GetProperty("properties").GetProperty("metamagic").GetProperty("const");

        string invalid = proposal.GetRawText().Replace(field, replacement, StringComparison.Ordinal);

        Assert.NotEqual(proposal.GetRawText(), invalid);

        string raw = """{"profile":"dotnet-build","options":{"configuration":"release"},"metamagic":""" + invalid + "}";

        FunctionCallContent call = new("build", "workspace_check", new Dictionary<string, object?> { ["metamagic"] = true })
        {
            RawRepresentation = OpenAI.Chat.ChatToolCall.CreateFunctionToolCall("build", "workspace_check", BinaryData.FromString(raw)),
        };

        attempt.Prepare(new(null, new(4, 4, 4096, 4096)), 0);

        Assert.True(attempt.Decode([call], [], 0).IsFailure);

        Assert.Null(attempt.Settle(0, null, true));
    }

    [Fact]
    public void Live_binding_loss_denies_process_start_even_after_a_valid_reservation()
    {
        var expected = Binding();

        bool active = false;

        var observation = new NativeCheckObservation("source", expected) { BindingCurrent = () => active };

        Assert.False(observation.Admit(expected, true, true, default));

        active = true;

        Assert.False(observation.Admit(expected, true, true, default));
    }

    private static NativeCheckBinding Binding() => new("source", "restore", "enabled", new ResourceLimits(),
        new("/dotnet", "/", default, 1, 1, true),
        new("11.0.101", 11, "/sdk", "11.0.1", "/runtime", "/", default, default, "/sdk/dotnet.dll", default, "sha"),
        new("/packages", default), new(new("/bin/sh", default, 1, 1), new("/sandbox", default, 1, 1)));
}
