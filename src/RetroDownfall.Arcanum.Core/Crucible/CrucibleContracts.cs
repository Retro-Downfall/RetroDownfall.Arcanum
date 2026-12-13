using System.Text.Json.Serialization;
using RetroDownfall.Arcanum.Core.Serialization;

namespace RetroDownfall.Arcanum.Core.Crucible;

/// <summary>The logical target and exact candidate and operator-owned acceptance revisions.</summary>
public sealed record CrucibleBinding(string Target, string CandidateRevision, string AcceptanceRevision);

/// <summary>A host-observed process and its bounded, protected evidence references.</summary>
public sealed record CrucibleEvidence(
    CrucibleProcessState ProcessState,
    int? ExitCode,
    CrucibleOutputState OutputState,
    string? WorkspaceRevision,
    string? ArtifactRevision,
    string? HarnessRevision,
    string? EnvironmentRevision,
    string? ProtectedOutputReference = null);

/// <summary>A reference to external accounting, whose owner retains the amounts and usage details.</summary>
public sealed record CrucibleAccountingReference(string Reference, CrucibleAccountingKind Kind);

public sealed record CrucibleRun(Guid RunId, CrucibleBinding Binding);

public sealed record CrucibleAttempt(Guid AttemptId, CrucibleRun Run);

public sealed record CrucibleOutcome(
    Guid OutcomeId,
    Guid RunId,
    Guid AttemptId,
    CrucibleBinding Binding,
    CrucibleVerdict Verdict,
    CrucibleEvidence Evidence,
    IReadOnlyList<CrucibleAccountingReference> Accounting)
{
    /// <summary>
    /// Checks an independently adjudicated pass against the expected binding and required process evidence.
    /// This never interprets a numeric exit code. The arbiter owns the acceptance expectation, and the
    /// caller owns provenance and durable identity checks.
    /// </summary>
    public bool IsPassFor(CrucibleBinding expected) =>
        Verdict == CrucibleVerdict.Pass
        && OutcomeId != Guid.Empty
        && RunId != Guid.Empty
        && AttemptId != Guid.Empty
        && Binding is not null
        && Binding == expected
        && !string.IsNullOrWhiteSpace(Binding.Target)
        && !string.IsNullOrWhiteSpace(Binding.CandidateRevision)
        && !string.IsNullOrWhiteSpace(Binding.AcceptanceRevision)
        && Evidence is { ProcessState: CrucibleProcessState.Completed, ExitCode: not null, OutputState: CrucibleOutputState.Complete }
        && string.Equals(Evidence.WorkspaceRevision, expected.CandidateRevision, StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(Evidence.HarnessRevision)
        && !string.IsNullOrWhiteSpace(Evidence.EnvironmentRevision);
}

[JsonConverter(typeof(StringOnlyJsonStringEnumConverter<CrucibleVerdict>))]
public enum CrucibleVerdict
{
    [JsonStringEnumMemberName("unknown")]
    Unknown,

    [JsonStringEnumMemberName("pass")]
    Pass,

    [JsonStringEnumMemberName("fail")]
    Fail,

    [JsonStringEnumMemberName("unavailable")]
    Unavailable,

    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    [JsonStringEnumMemberName("incomplete")]
    Incomplete,

    [JsonStringEnumMemberName("notRun")]
    NotRun,
}

[JsonConverter(typeof(StringOnlyJsonStringEnumConverter<CrucibleProcessState>))]
public enum CrucibleProcessState
{
    [JsonStringEnumMemberName("unknown")]
    Unknown,

    [JsonStringEnumMemberName("notStarted")]
    NotStarted,

    [JsonStringEnumMemberName("completed")]
    Completed,

    [JsonStringEnumMemberName("unavailable")]
    Unavailable,

    [JsonStringEnumMemberName("cancelled")]
    Cancelled,

    [JsonStringEnumMemberName("interrupted")]
    Interrupted,
}

[JsonConverter(typeof(StringOnlyJsonStringEnumConverter<CrucibleOutputState>))]
public enum CrucibleOutputState
{
    [JsonStringEnumMemberName("unknown")]
    Unknown,

    [JsonStringEnumMemberName("unavailable")]
    Unavailable,

    [JsonStringEnumMemberName("complete")]
    Complete,

    [JsonStringEnumMemberName("truncated")]
    Truncated,

    [JsonStringEnumMemberName("incomplete")]
    Incomplete,
}

[JsonConverter(typeof(StringOnlyJsonStringEnumConverter<CrucibleAccountingKind>))]
public enum CrucibleAccountingKind
{
    [JsonStringEnumMemberName("unknownCost")]
    UnknownCost,

    [JsonStringEnumMemberName("pricedUsage")]
    PricedUsage,

    [JsonStringEnumMemberName("subscriptionCapacity")]
    SubscriptionCapacity,
}
