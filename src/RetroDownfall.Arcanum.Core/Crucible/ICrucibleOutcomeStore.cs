using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Core.Crucible;

public interface ICrucibleOutcomeStore
{
    Task<Result<CrucibleOutcome>> ReadAsync(Guid outcomeId, CancellationToken cancellationToken);

    Task<Result> RecordAsync(CrucibleOutcome outcome, CancellationToken cancellationToken);
}
