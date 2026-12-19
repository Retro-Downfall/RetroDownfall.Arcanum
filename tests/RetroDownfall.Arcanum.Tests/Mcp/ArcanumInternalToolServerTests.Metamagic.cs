using System.Text.Json;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Mcp.Protocol;

namespace RetroDownfall.Arcanum.Tests.Mcp;

public sealed partial class ArcanumInternalToolServerTests
{
    [Theory]
    [InlineData("alpha\nbeta", 2, 2, true, "beta")]
    [InlineData("alpha\nbeta\n", 2, 3, false, "beta")]
    [InlineData("alpha\nbeta\n", 3, 3, false, "")]
    [InlineData("alpha\r\nbeta\r\n", 1, 2, true, "alpha\r\nbeta")]
    [InlineData("\n", 1, 1, true, "")]
    [InlineData("", 1, 1, false, "")]
    public async Task Native_read_proves_only_complete_ranges_privately(
        string content, int start, int end, bool complete, string expected)
    {
        _workspace.WriteFile("notes/proof.txt", content);

        await using TestMcpSession session = await CreateSessionAsync();

        NativeReadFileObservation observation = new();

        using IDisposable call = PersistedToolInvocationAmbient.Begin(new(Guid.NewGuid(), Guid.NewGuid())
        {
            ReadFileObservation = observation,
        });

        McpToolsCallResultWire result = await session.CallToolAsync("read_file", ReadFileArguments(start, end));

        Assert.False(result.IsError);

        Assert.Equal(expected, Assert.Single(result.Content).Text);

        Assert.Null(result.Meta);

        if (complete)
        {
            NativeReadFileEvidence evidence = Assert.IsType<NativeReadFileEvidence>(observation.Completed);

            Assert.Equal(start, evidence.StartLine);

            Assert.Equal(end, evidence.EndLine);

            Assert.True(evidence.Input.IsCurrent());
        }
        else
        {
            Assert.Null(observation.Completed);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bound_native_read_refuses_replacement_of_either_input_even_if_path_and_content_match(bool replacePrerequisite)
    {
        const string relativePath = "notes/proof.txt";

        const string readyPath = "notes/ready.txt";

        string file = _workspace.WriteFile(relativePath, "marker\n");

        string ready = _workspace.WriteFile(readyPath, "ready\n");

        NativeReadFileInput expected = Assert.IsType<NativeReadFileInput>(
            NativeReadFileInput.TryCapture(_workspace.Root, relativePath));

        NativeReadFileInput prerequisite = Assert.IsType<NativeReadFileInput>(
            NativeReadFileInput.TryCapture(_workspace.Root, readyPath));

        string replaced = replacePrerequisite ? ready : file;

        File.Move(replaced, replaced + ".old");

        _workspace.WriteFile(replacePrerequisite ? readyPath : relativePath, replacePrerequisite ? "ready\n" : "marker\n");

        Assert.Equal(replacePrerequisite, expected.IsCurrent());

        Assert.Equal(!replacePrerequisite, prerequisite.IsCurrent());

        await using TestMcpSession session = await CreateSessionAsync();

        NativeReadFileObservation observation = new(expected, prerequisite);

        using IDisposable call = PersistedToolInvocationAmbient.Begin(new(Guid.NewGuid(), Guid.NewGuid())
        {
            ReadFileObservation = observation,
        });

        McpToolsCallResultWire result = await session.CallToolAsync("read_file", ReadFileArguments(1, 1));

        Assert.True(result.IsError);

        Assert.DoesNotContain("marker", Assert.Single(result.Content).Text, StringComparison.Ordinal);

        Assert.True(observation.InputRejected);

        Assert.Null(observation.Completed);
    }

    [Fact]
    public async Task Metamagic_chain_rechecks_earlier_ancestors_after_async_authority_check()
    {
        _workspace.WriteFile("notes/proof.txt", "marker");

        _workspace.WriteFile("b.txt", "second");

        string first = _workspace.WriteFile("a.txt", "first");

        NativeReadFileInput Bind(string path) => Assert.IsType<NativeReadFileInput>(
            NativeReadFileInput.TryCapture(_workspace.Root, path));

        await using TestMcpSession session = await CreateSessionAsync();

        NativeReadFileObservation observation = new(Bind("notes/proof.txt"), Bind("b.txt"))
        {
            Ancestors = [Bind("a.txt")],
            CheckAuthority = async token =>
            {
                await File.WriteAllTextAsync(first, "changed", token);

                return true;
            },
        };

        using IDisposable call = PersistedToolInvocationAmbient.Begin(new(Guid.NewGuid(), Guid.NewGuid())
        {
            ReadFileObservation = observation,
        });

        var result = await session.CallToolAsync("read_file", ReadFileArguments(1, 1));

        Assert.True(result.IsError);

        Assert.True(observation.InputRejected);

        Assert.Null(observation.Completed);

        Assert.DoesNotContain("marker", Assert.Single(result.Content).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Native_read_produces_no_reuse_evidence_for_an_oversize_result()
    {
        _workspace.WriteFile("notes/proof.txt", new string('x', 16_384) + "\n");

        await using TestMcpSession session = await CreateSessionAsync(
            intelligenceSettings: RetroDownfall.Arcanum.Core.Configuration.ArcanumRuntimeDefaults.Intelligence
                with { ToolOutputCapBytes = 4096 },
            maxJsonRpcLineBytes: 16_384);

        NativeReadFileObservation observation = new();

        using IDisposable call = PersistedToolInvocationAmbient.Begin(new(Guid.NewGuid(), Guid.NewGuid())
        {
            ReadFileObservation = observation,
        });

        McpToolsCallResultWire result = await session.CallToolAsync("read_file", ReadFileArguments(1, 1));

        Assert.True(result.IsError);

        Assert.Null(observation.Completed);
    }

    [Fact]
    public async Task Bound_native_read_with_valid_files_refuses_revoked_qualification_at_handoff()
    {
        const string relativePath = "notes/proof.txt";

        const string readyPath = "notes/ready.txt";

        _workspace.WriteFile(relativePath, "marker\n");

        _workspace.WriteFile(readyPath, "ready\n");

        NativeReadFileInput expected = Assert.IsType<NativeReadFileInput>(
            NativeReadFileInput.TryCapture(_workspace.Root, relativePath));

        NativeReadFileInput prerequisite = Assert.IsType<NativeReadFileInput>(
            NativeReadFileInput.TryCapture(_workspace.Root, readyPath));

        await using TestMcpSession session = await CreateSessionAsync();

        NativeReadFileObservation observation = new(expected, prerequisite) { CheckAuthority = _ => Task.FromResult(false) };

        using IDisposable call = PersistedToolInvocationAmbient.Begin(new(Guid.NewGuid(), Guid.NewGuid())
        {
            ReadFileObservation = observation,
        });

        McpToolsCallResultWire result = await session.CallToolAsync("read_file", ReadFileArguments(1, 1));

        Assert.True(result.IsError);

        Assert.DoesNotContain("marker", Assert.Single(result.Content).Text, StringComparison.Ordinal);

        Assert.True(observation.InputRejected);

        Assert.Null(observation.Completed);
    }

    private static JsonElement ReadFileArguments(int start, int end) =>
        JsonSerializer.SerializeToElement(
            new ReadFileChunkParams
            {
                RelativePath = "notes/proof.txt",
                StartLine = start,
                EndLine = end,
            },
            McpJsonSerializerContext.Default.ReadFileChunkParams);
}
