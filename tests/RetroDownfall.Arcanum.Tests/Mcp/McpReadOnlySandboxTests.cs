using System.Text.Json;
using Microsoft.Extensions.AI;
using RetroDownfall.Arcanum.Infrastructure.Mcp;
using RetroDownfall.Arcanum.Infrastructure.Workspaces;
using RetroDownfall.Arcanum.Tests.Support;
using RetroDownfall.Arcanum.Tests.Workspaces;

namespace RetroDownfall.Arcanum.Tests.Mcp;

[Collection("WorkspacePathPolicy")]
public sealed class McpReadOnlySandboxTests : IAsyncLifetime
{
    private readonly TempWorkspace _workspace = new();

    public Task InitializeAsync() => _workspace.InitializeAsync();

    public Task DisposeAsync() => _workspace.DisposeAsync();

    [SkippableFact]
    public async Task Read_only_stdio_server_remains_available_under_Guild_fence_without_workspace_writes()
    {
        Skip.IfNot(OperatingSystem.IsMacOS() && File.Exists("/usr/bin/sandbox-exec"),
            "This live fixture uses the macOS jail.");

        using IDisposable history = WorkspaceMutationFence.IsolateProcessHistoryForTests();

        using IDisposable registration = WorkspaceMutationFence.Install(new WorkspaceMutationFenceProcessTests.ProtectedFence());

        string script = Path.Combine(_workspace.Root, "server.sh");

        await File.WriteAllTextAsync(script, """
            while IFS= read -r line; do
              case "$line" in
                *'"id":'*)
                  id=${line#*'"id":'}
                  id=${id%%,*}
                  id=${id%%\}*}
                  ;;
                *) continue ;;
              esac
              case "$line" in
                *'"method":"initialize"'*)
                  result='{"protocolVersion":"2025-03-26","capabilities":{"tools":{}},"serverInfo":{"name":"fixture","version":"1"}}'
                  ;;
                *'"method":"tools/list"'*)
                  result='{"tools":[{"name":"probe","description":"Read only","inputSchema":{"type":"object"}}]}'
                  ;;
                *'"method":"tools/call"'*)
                  if printf 'failed containment' 2>/dev/null >write-marker; then
                    outcome='write allowed'
                  else
                    outcome='write denied'
                  fi
                  result='{"content":[{"type":"text","text":"'"$outcome"'"}]}'
                  ;;
                *) continue ;;
              esac
              printf '{"jsonrpc":"2.0","id":%s,"result":%s}\n' "$id" "$result"
            done
            """);

        string json = $$"""
            { "mcpServers": { "confined": { "command": "/bin/sh", "args": ["server.sh"],
              "cwd": {{JsonSerializer.Serialize(_workspace.Root, McpConfigJsonSerializerContext.Default.String)}},
              "readOnlySandbox": true, "alwaysOn": false } } }
            """;

        McpConfig config = JsonSerializer.Deserialize(json, McpConfigJsonSerializerContext.Default.McpConfig)!;

        await using McpConnectionManager manager = McpConnectionManagerHarness.Create();

        await manager.RegisterFromConfigAsync(config, scopeWorkingDirectory: null, CancellationToken.None);

        var started = await manager.StartAsync("confined", workingDirectory: null);

        Assert.True(started.IsSuccess, started.IsFailure ? started.Error.Message : null);

        AIFunction tool = Assert.IsAssignableFrom<AIFunction>(await manager.GetToolAsync("confined", "probe", workingDirectory: null));

        object? result = await tool.InvokeAsync(new AIFunctionArguments(), CancellationToken.None);

        Assert.Contains("write denied", result?.ToString());

        Assert.False(File.Exists(Path.Combine(_workspace.Root, "write-marker")));
    }
}
