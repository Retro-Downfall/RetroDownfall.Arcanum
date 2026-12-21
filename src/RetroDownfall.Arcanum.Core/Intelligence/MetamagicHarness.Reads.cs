using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RetroDownfall.Arcanum.Core.Intelligence;

internal sealed partial class MetamagicHarness
{
    // Recognize only a complete list of literal requests. A conditional, a result-dependent
    // target, or an unrecognized trailing instruction cannot introduce a batch.
    private const string LineRange = @"lines? (?<range>[1-9][0-9]{0,6}(?:-[1-9][0-9]{0,6})?) of ";

    private const string FileName = @"`(?<path>[^`]{1,256})`";

    private const string Identifier = @"[a-z_][a-z0-9_]{0,63}";

    private const string RangePattern = @"(?:" + Identifier + @" (?:on|from) )?" + LineRange + FileName;

    private const string Subject = @"the [a-z]{1,32}(?: [a-z]{1,32})? ";

    private const string Fallback = @"(?<fallback>(?:stop (?:immediately )?and )?(?:return|answer|reply|report) [a-z0-9_-]{1,64})";

    private const string ReadResult = @"(?:the|that|this) (?:first )?read ";

    private const string Success = @"(?:it can be read|readable|successful|(?:it |" + ReadResult + @")succeeds)";

    private const string Failure = @"(?:unavailable|(?:it |" + ReadResult + @")fails)";

    private const string Field = @"(?:(?:only |just )?(?:the )?(?:" + Identifier + @" value|value of " + Identifier + @"|" + Identifier + @") (?:on|from) )?";

    // Match the entire instruction. A negative clause must terminate in a response and
    // explicitly switch back to success before the second range can be proposed.
    [GeneratedRegex(@"\A(?:review|read|check|open|inspect) (?:" + Subject + @"on )?" + LineRange
        + @"(?:" + Subject + @"(?:in )?)?" + FileName + @"\. (?:if " + Success + @",? "
        + @"|if " + Failure + @",? " + Fallback + @"\. (?:only )?on success,? )"
        + @"(?:read|return|report|give) " + Field + LineRange + FileName
        + @"(?: alone|, just its value)?(?:\. (?:otherwise|on failure) " + Fallback + @")?\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SuccessPair();

    private const string SequenceTarget = @"(?:read|inspect|open) " + LineRange
        + @"(?:" + FileName + @"|(?<path>[a-z0-9_./-]{1,256}))";

    // This grammar supplies an optional argument example only. It never authorizes a call.
    [GeneratedRegex(@"\A" + SequenceTarget + @"\. (?:only )?if (?:it|that|the (?:first )?read) succeeds,? "
        + SequenceTarget + @"(?:\. If the file is shorter, (?:use|accept) (?:the )?(?:lines returned|available lines))?"
        + @"(?:\. (?:return|report|answer) [a-z0-9 -]{1,128})?(?:\. Do not modify files)?\.?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OrderedRequest();

    internal MetamagicReadPair? RequestedSequence(string prompt)
    {
        if (Manifest?.UsesSequence != true || prompt is not { Length: > 0 and <= 4096 } || !Ascii.IsValid(prompt)) return null;

        string text = prompt.Trim().Replace(" through ", "-", StringComparison.OrdinalIgnoreCase);

        var reads = Extract(OrderedRequest().Match(text));

        return reads is [var first, var second] && MetamagicPlan.ValidLiteral(first) && MetamagicPlan.ValidLiteral(second)
            ? new(first, second) : null;
    }

    private const string JoinPattern = @"(?:commas?|spaces?|hyphens?|slashes?|newlines?)";

    private const string FormatPattern = @"(?: in that order)?(?:, separated by " + JoinPattern + @"(?: with no spaces)?)?"
        + @"(?:\. Return (?:just |only )?(?:their |the )?values(?: joined with " + JoinPattern + @")?(?: in [a-z0-9_-]{1,256} order)?)?\.?";

    [GeneratedRegex(@"\A(?:read|look up|give (?:only )?the values of) " + RangePattern
        + @"(?:(?:, |,? and )" + RangePattern + @"){1,7}" + FormatPattern + @"\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IndependentList();

    internal ImmutableArray<MetamagicLiteral> IndependentReads(string prompt)
    {
        if (Manifest?.Scope != "reads" || prompt is not { Length: > 0 and <= 4096 } || !Ascii.IsValid(prompt)) return [];

        var match = IndependentList().Match(prompt.Trim());

        return Extract(match);
    }

    internal (MetamagicLiteral First, MetamagicLiteral Second, bool HasFallback)? ConditionalReads(string prompt)
    {
        if (Manifest?.Scope != "reads" || prompt is not { Length: > 0 and <= 4096 } || !Ascii.IsValid(prompt)) return null;

        var match = SuccessPair().Match(prompt.Trim());

        var reads = Extract(match);

        if (reads.Length != 2 || match.Groups["fallback"].Captures.Count > 1) return null;

        return (reads[0], reads[1], match.Groups["fallback"].Success);
    }

    private static ImmutableArray<MetamagicLiteral> Extract(Match match)
    {
        if (!match.Success) return [];

        var paths = match.Groups["path"].Captures;

        var ranges = match.Groups["range"].Captures;

        var reads = ImmutableArray.CreateBuilder<MetamagicLiteral>(paths.Count);

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < paths.Count; i++)
        {
            var path = paths[i].Value;

            if (!SimplePath().IsMatch(path) || !seen.Add(path)) return [];

            var range = ranges[i].Value.Split('-');

            int start = int.Parse(range[0], CultureInfo.InvariantCulture);

            int end = range.Length == 1 ? start : int.Parse(range[1], CultureInfo.InvariantCulture);

            if (start > MetamagicPlan.MaxStartLine || end < start || end - start >= MetamagicPlan.MaxReadLines) return [];

            reads.Add(new(path, start, end));
        }

        return reads.MoveToImmutable();
    }
}
