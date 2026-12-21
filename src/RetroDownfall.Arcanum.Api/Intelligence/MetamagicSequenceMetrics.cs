using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Attempt-local observations. No arguments, tool results, paths or speculative savings.</summary>
internal sealed class MetamagicSequenceMetrics(ILogger logger, Guid attempt) : IDisposable
{
    private int _singleReads;

    private int _proposed;

    private bool _hasProposal;

    private int _accepted;

    private int _rejected;

    private int _disposed;

    internal int Opportunities { get; set; }

    internal int NoPlan { get; set; }

    internal int Dispatched { get; set; }

    internal int Exact { get; set; }

    internal int Eof { get; set; }

    internal int GuardMisses { get; set; }

    internal int Batches { get; set; }

    internal int Selections { get; set; }

    internal int Corrections { get; set; }

    // Observe before Decode strips the extension from the call sent to MCP.
    internal void ObserveActor(List<FunctionCallContent> calls)
    {
        if (calls is [{ Name: "read_file" }]) _singleReads++;

        _hasProposal = calls.Exists(call => call.Arguments?.Keys.Any(key =>
            string.Equals(key, "metamagic", StringComparison.OrdinalIgnoreCase)) == true);

        if (_hasProposal) _proposed++;
    }

    internal void ObserveProposal(string outcome)
    {
        if (!_hasProposal) return;

        if (outcome == "authored") _accepted++;
        else if (outcome == "rejected") _rejected++;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        logger.LogInformation(
            "Metamagic metrics {Attempt} {Opportunities} {SingleReads} {NoPlan} {Proposed} {Accepted} {Rejected} {Dispatched} {Exact} {Eof} {GuardMisses} {Batches} {Selections} {Corrections}",
            attempt, Opportunities, _singleReads, NoPlan, _proposed, _accepted, _rejected, Dispatched,
            Exact, Eof, GuardMisses, Batches, Selections, Corrections);
    }
}
