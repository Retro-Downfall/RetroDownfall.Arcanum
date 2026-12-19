using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace RetroDownfall.Arcanum.Api.Intelligence;

/// <summary>Observe the existing routing decision. No callback can admit a tool or grant execution authority.</summary>
internal sealed class MetamagicContinuation
{
    private readonly Guid _id = Guid.NewGuid();

    private readonly byte[] _key;

    private readonly string _registration;

    private int _settled;

    internal MetamagicContinuation(ILogger log, byte[] key, InferenceWorkAttempt attempt, string revision,
        string? author, int round, MetamagicAttempt.Callback? action, string fallback)
    {
        _key = key;

        string scope = FormattableString.Invariant($"{attempt.Work.Id:D}|{attempt.Id:D}|{revision}|{author}|{round}");

        if (action is null)
        {
            _registration = string.Empty;

            log.LogInformation("Metamagic callback {CallbackId} fallback {Scope} {Reason}", _id, scope, fallback);

            return;
        }

        // V1 admits only these closed literal forms. The normalized fields exclude provider formatting.
        var (root, guard, successor) = action.Decision switch
        {
            MetamagicAttempt.ReadDecision read =>
                (Literal(read.Predecessor), "readRangeCompleted", Literal(read.Successor)),
            MetamagicAttempt.BuildDecision { Verify: true } =>
                ("workspace_check:dotnet-test:release", "requiredTestPassed:CheckedTest.Required", "workspace_check:dotnet-test:debug"),
            MetamagicAttempt.BuildDecision =>
                ("workspace_check:dotnet-build:release", "buildSucceeded:CheckedTests.csproj", "workspace_check:dotnet-test:release"),
            _ => throw new InvalidOperationException("Unknown Metamagic decision."),
        };

        string plan = action.Decision is MetamagicAttempt.ReadDecision { PlanFingerprint: { } fingerprint, NodeId: { } id }
            ? Seal("plan-v2", fingerprint, id)
            : Seal("plan-v1", root, guard, successor);

        string arguments = Seal("action-v1", successor);

        string binding = $"{scope}|{action.Decision.Id:D}|{action.PredecessorReceipt:D}|{plan}|{arguments}";

        _registration = Seal("register", _id.ToString("D"), binding);

        log.LogInformation("Metamagic callback {CallbackId} register {Binding}", _id, binding + "|" + _registration);
    }

    private static string Literal(MetamagicAttempt.ReadArguments read) =>
        string.Create(CultureInfo.InvariantCulture, $"read_file:{read.StartLine}:{read.EndLine}:{read.RelativePath}");

    // A fresh witness key keeps even low-entropy action arguments out of diagnostic dictionary lookups.
    private string Seal(params string[] fields) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(string.Join('\0', fields))));

    internal void Confirm(ILogger log, Guid receipt)
    {
        if (_registration.Length == 0 || receipt == Guid.Empty || Interlocked.Exchange(ref _settled, 1) != 0) return;

        string seal = Seal("confirmed", _registration, receipt.ToString("D"));

        log.LogInformation("Metamagic callback {CallbackId} confirmed {Receipt} {Seal}", _id, receipt, seal);
    }

    internal void Retire(ILogger log, string reason)
    {
        if (Interlocked.Exchange(ref _settled, 1) == 0)
            log.LogInformation("Metamagic callback {CallbackId} retired {Reason}", _id, reason);
    }
}
