using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Platform;
using RetroDownfall.Arcanum.Core.Sanctum;
using RetroDownfall.Arcanum.Infrastructure.Platform;
using RetroDownfall.Arcanum.Infrastructure.ProcessExecution;

namespace RetroDownfall.Arcanum.Infrastructure.Mcp;

/// <summary>Runs a local MCP server with no file writes, network access, or child processes.</summary>
internal sealed class ReadOnlyMcpStdioTransport(
    string command,
    IReadOnlyList<string> arguments,
    string? workingDirectory,
    IReadOnlyDictionary<string, string> environment,
    ILogger logger) : IClientTransport
{
    public string Name => "read-only stdio";

    public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!Path.IsPathFullyQualified(command)
            || !SymlinkPathResolver.TryResolveCanonicalPath(command, out string? executable)
            || executable is null || !File.Exists(executable)
            || Path.GetDirectoryName(executable) is not { } executableDirectory
            || !ChildProcessSandboxRoots.TryResolveReadOnlyToolRoot(executableDirectory, out string? runtimeRoot)
            || workingDirectory is null
            || !ChildProcessSandboxRoots.TryResolveReadOnlyToolRoot(workingDirectory, out string? packageRoot))
        {
            throw new InvalidOperationException(
                "A readOnlySandbox MCP server requires an absolute executable and an explicit working directory outside Arcanum's protected data roots.");
        }

        ProcessStartInfo start = new(executable)
        {
            WorkingDirectory = packageRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment.Clear();

        foreach ((string name, string value) in environment)
        {
            start.Environment[name] = value;
        }

        ChildProcessSandboxRequest request = new()
        {
            ReadWriteRoots = [],
            ReadOnlyRoots = [packageRoot],
            ReadExecuteRoots = [runtimeRoot],
            RequireAppliedFilesystemJail = true,
            WindowsPathBoundaryRequired = true,
            DenyFileWrites = true,
            DenyNetwork = true,
            DenyProcessFork = true,
            ConfineMetadataToRoots = true,
            ConfineProcessInformation = true,
            AllowUname = true,
            ToolName = "mcp read-only stdio",
        };

        ProcessSession session = new(start, logger);

        try
        {
            return await session.ConnectAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);

            throw;
        }
    }

    private sealed class ProcessSession(ProcessStartInfo start, ILogger logger) : ITransport
    {
        private readonly Process _process = new() { StartInfo = start };

        private ChildProcessSandboxApplyResult? _sandbox;

        private ProcessResourceLimiterResult? _job;

        private ITransport? _transport;

        private Task _stderr = Task.CompletedTask;

        private int? _processId;

        private int _disposed;

        public string? SessionId => _transport!.SessionId;

        public ChannelReader<JsonRpcMessage> MessageReader => _transport!.MessageReader;

        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default) =>
            _transport!.SendMessageAsync(message, cancellationToken);

        internal async Task<ITransport> ConnectAsync(ChildProcessSandboxRequest request, CancellationToken cancellationToken)
        {
            _sandbox = ChildProcessFilesystemJail.Apply(_process.StartInfo, request, logger);

            if (_sandbox.Status != ChildProcessSandboxApplyStatus.Applied)
            {
                throw new InvalidOperationException(_sandbox.Detail ?? "The read-only MCP sandbox could not be applied.");
            }

            if (OperatingSystem.IsWindows())
            {
                // The broker waits for the private signal before launching the untrusted target.
                // The job makes room for exactly the broker and one tool process, and kills on close.
                _job = new ProcessResourceLimiter().Apply(_process.StartInfo, new ResourceLimits(
                    MaxProcessMemoryMb: 0, MaxProcessCount: 1, MaxFileWriteMb: 0, ProcessTimeoutSeconds: 0,
                    MaxCpuSeconds: 0, MaxMemoryMb: 0, MaxFileDescriptors: 0));

                if (_job.Error is not null || _job.AssignAfterStart is null || _job.ReserveBrokerSlot is null
                    || _sandbox.WindowsJobAssignedSignalPath is null)
                {
                    throw new InvalidOperationException("The Windows MCP sandbox could not establish its process job.");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (!_process.Start())
            {
                throw new InvalidOperationException("The read-only MCP process did not start.");
            }

            _processId = _process.Id;

            if (_job is not null && (CappedChildProcessRunner.BindToJobObject(_job, _sandbox, _process) is not null
                || !ChildProcessFilesystemJail.ConfirmWindowsJobAssignment(_sandbox)))
            {
                throw new InvalidOperationException("The Windows MCP process could not be confined to its job.");
            }

            _stderr = _process.StandardError.BaseStream.CopyToAsync(Stream.Null);

            var output = new McpLineReadStream(_process.StandardOutput.BaseStream, McpSecurityLimits.MaxJsonRpcLineBytes);

            _transport = await new StreamClientTransport(_process.StandardInput.BaseStream, output)
                .ConnectAsync(cancellationToken).ConfigureAwait(false);

            return this;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                if (_job?.CleanupAsync is { } closeJob)
                {
                    await closeJob(_processId ?? -1).ConfigureAwait(false);
                }

                if (_processId is not null)
                {
                    // Also handles a failed Windows assignment, when the broker was outside the job.
                    ProcessTreeKiller.TryKillEntireTree(_process, logger, "read-only MCP stop");

                    await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }

                if (ChildProcessFilesystemJail.RestoreWindowsAppContainerState(_sandbox, logger))
                {
                    _ = ChildProcessFilesystemJail.CleanupTempPaths(_sandbox?.OwnedArtifactsToCleanup);
                }
            }
            finally
            {
                try
                {
                    if (_transport is not null)
                    {
                        await _transport.DisposeAsync().ConfigureAwait(false);
                    }

                    await _stderr.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                finally
                {
                    _process.Dispose();
                }
            }
        }
    }

    private sealed class McpLineReadStream(Stream inner, int limit) : Stream
    {
        private int _lineBytes;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);

            Account(buffer.AsSpan(offset, read));

            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

            Account(buffer.Span[..read]);

            return read;
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private void Account(ReadOnlySpan<byte> bytes)
        {
            foreach (byte value in bytes)
            {
                if (value == (byte)'\n')
                {
                    _lineBytes = 0;
                }
                else if (++_lineBytes > limit)
                {
                    throw new IOException("A read-only MCP server exceeded the JSON-RPC message size limit.");
                }
            }
        }
    }
}
