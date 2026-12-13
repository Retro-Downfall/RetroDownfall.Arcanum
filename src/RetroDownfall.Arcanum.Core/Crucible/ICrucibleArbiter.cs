using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Core.Crucible;

/// <summary>
/// Evaluates observations against the independently owned acceptance revision. Any expected exit code
/// is declared there, so it cannot be supplied by an observation or inferred from its value.
/// </summary>
public interface ICrucibleArbiter
{
    Task<Result<CrucibleOutcome>> AdjudicateAsync(
        CrucibleAttempt attempt,
        CrucibleEvidence evidence,
        IReadOnlyList<CrucibleAccountingReference> accounting,
        CancellationToken cancellationToken);
}
