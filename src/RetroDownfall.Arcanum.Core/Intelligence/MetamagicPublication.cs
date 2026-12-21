using System.Text.Json.Serialization;
using RetroDownfall.Arcanum.Core.Primitives;

namespace RetroDownfall.Arcanum.Core.Intelligence;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record MetamagicCommand(Guid CommandId, long ExpectedGeneration, string Action, Guid? Qualification = null);

public sealed record MetamagicStatus(long Generation, string EffectiveRevision, string? PreviousRevision, string Reason,
    string? Contract, MetamagicQualification[] Qualifications);

public sealed record MetamagicQualification(Guid Id, string? Revision, string Reason, int? Families, double? LowerCompletion,
    double? LowerSaving, double? CallDelta, long? TailMs, int? Failures, int? Abstentions, long? OverheadTokens, long? BreakEvenTasks);

internal sealed record MetamagicReceipt(MetamagicCommand Command, MetamagicStatus Response);

internal sealed record MetamagicPublication(long Generation, Guid? Active, Guid? Previous)
{
    internal static readonly Error Conflict = new(ErrorCodes.Security.IdempotencyConflict,
        "The command or expected Metamagic generation conflicts with recorded state.");

    internal static readonly Error Invalid = new(ErrorCodes.Validation.InvalidBody,
        "The Metamagic command is invalid or the requested revision is ineligible.");

    internal static readonly MetamagicPublication Initial = new(0, null, null);

    internal Result<MetamagicPublication> Select(MetamagicCommand command, IReadOnlyDictionary<Guid, MetamagicAttestation?> records)
    {
        if (command.CommandId == Guid.Empty || command.ExpectedGeneration < 0) return Invalid;

        if (Generation != command.ExpectedGeneration || Generation == long.MaxValue) return Conflict;

        var id = command.Qualification;

        if (command.Action == "revoke" && id.HasValue && records.ContainsKey(id.Value))
            return new MetamagicPublication(Generation + 1, Active == id ? null : Active, Previous == id ? null : Previous);

        if (command.Action == "ordinary" && id is null)
            return new MetamagicPublication(Generation + 1, null, Active ?? Previous);

        if (command.Action == "rollback" && id is null) id = Previous;
        else if (command.Action != "activate") return Invalid;

        if (id is null || id == Active || records.GetValueOrDefault(id.Value)?.Measurement?.Eligible != true) return Invalid;

        return new MetamagicPublication(Generation + 1, id, Active);
    }

    internal MetamagicStatus Describe(string? contract, IReadOnlyDictionary<Guid, MetamagicAttestation?> records)
    {
        string? Revision(Guid? id) => id.HasValue && records.GetValueOrDefault(id.Value) is { Measurement.Eligible: true } record
            ? record.Binding.Revision : null;

        string? active = Revision(Active);

        string reason = active is not null ? "qualified" : Active.HasValue ? "ineligible"
            : Generation == 0 ? "noSelection" : "operator";

        return new(Generation, active ?? "ordinary", Revision(Previous), reason, contract, records.Select(pair =>
        {
            var record = pair.Value;

            var score = record?.Measurement;

            return new MetamagicQualification(pair.Key, record?.Binding.Revision, score?.Decision ?? record?.Stage ?? "incompatible",
                score?.Families, score?.LowerCompletion, score?.LowerSaving, score?.CallDelta, score?.TailMs,
                score?.Failures, score?.Abstentions, score?.OverheadTokens, score?.BreakEvenTasks);
        }).ToArray());
    }
}
