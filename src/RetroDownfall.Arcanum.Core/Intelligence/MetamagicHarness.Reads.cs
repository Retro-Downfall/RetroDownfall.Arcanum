using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RetroDownfall.Arcanum.Core.Intelligence;

internal sealed partial class MetamagicHarness
{
    // Recognize only a complete list of literal requests. A conditional, a result-dependent
    // target, or an unrecognized trailing instruction cannot introduce a batch.
    private const string RangePattern = @"(?:[a-z_][a-z0-9_]{0,63} (?:on|from) )?lines? (?<range>[1-9][0-9]{0,6}(?:-[1-9][0-9]{0,6})?) of `(?<path>[^`]{1,256})`";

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
