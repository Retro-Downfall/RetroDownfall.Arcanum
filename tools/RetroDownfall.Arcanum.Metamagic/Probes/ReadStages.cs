using System.Globalization;
using System.Text.Json.Nodes;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>Read one chronological, single-attempt trace. Every stage and every fallback must have an owner.</summary>
internal static class ReadStages
{
    internal static string? Validate(JsonObject raw, string? revision, bool offered, bool consumed, JsonObject diagnostic, bool firstOnly = false, bool independent = false)
    {
        var lines = ProbeEvidence.Messages(raw["logs"]);

        var routes = lines.Where(r => r is ["Metamagic", "applicability", ..]).ToArray();

        if (revision == null) Wire.Require(routes.Length == 0, "ordinary");
        else
        {
            Wire.Require(routes is [[_, _, _, _, _]] && routes[0][2] == revision && routes[0][3] == (offered || independent ? "applied" : "ordinary")
                && routes[0][4].Length is >= 1 and <= 16 && routes[0][4].All(char.IsAsciiDigit), "applicability");

            diagnostic["applicabilityUs"] = long.Parse(routes[0][4], CultureInfo.InvariantCulture);
        }

        string[][] stages = lines.Where(row => row is ["Metamagic",
            "proposal" or "input" or "guard" or "settlement" or "handoff" or "dispatch" or "selection", ..]).ToArray();

        var callbacks = ProbeEvidence.Messages(raw["callbackLogs"]);

        int rounds = raw["hostEvents"]!.AsArray().Count(e => e!["type"]?.ToString() == "toolCall");

        if (independent)
        {
            Wire.Require(!offered && !consumed && firstOnly, "batchProposal");

            // Several native reads from one provider response settle as one round.
            rounds = raw["physicalSends"]!.AsArray().Count(s => s!["reply"]?["toolCalls"] is JsonArray { Count: > 0 });
        }

        if ((!offered && !independent) || rounds == 0)
        {
            Wire.Require(stages.Length == 0 && callbacks.Length == 0 && !consumed, "ordinary");

            return null;
        }

        Wire.Require(rounds <= (independent ? 3 : 2) && stages.Length > 0 && stages[0].Length >= 3 && Transport.ValidId(stages[0][2]), "attempt");

        string attempt = stages[0][2];

        int position = 0;

        int Count(string name, string value) => stages.Count(row => row[1] == name && row[^1] == value);

        foreach (string outcome in new[] { "authored", "absent", "rejected", "retained", "notOffered" })
            diagnostic[outcome] = Count("proposal", outcome);

        diagnostic["inputBound"] = Count("input", "bound");

        diagnostic["inputUnavailable"] = Count("input", "unavailable");

        diagnostic["guardPassed"] = Count("guard", "passed");

        diagnostic["guardMiss"] = Count("guard", "missed");

        diagnostic["consumed"] = Count("handoff", "consumed");

        diagnostic["confirmed"] = Count("dispatch", "confirmed");

        diagnostic["retired"] = Count("dispatch", "retired") + Count("proposal", "retired");

        diagnostic["declined"] = stages.Count(r => r is [_, "selection", _, _, _, "declined", ..]);

        diagnostic["zeroEligible"] = stages.Count(r => r is [_, "settlement", _, _, "0", ..]);

        diagnostic["unknown"] = stages.Count(r => r[^1] == "unknown");

        string[][] fallback = callbacks.Where(row => row is [_, _, _, "fallback", ..]).ToArray();

        diagnostic["fallback"] = fallback.Length;

        string work = raw["workId"].Text();

        var completions = Transport.CompletedUsage(raw["hostEvents"]!.AsArray());

        var seen = new HashSet<string>(StringComparer.Ordinal);

        Wire.Require(Transport.ValidId(work) && fallback.Length == rounds - (consumed ? 1 : 0)
            && callbacks.Length == fallback.Length + (consumed ? 2 : 0) && !diagnostic["unknown"].Positive(), "callbackCount");

        string Take(int round, string name, string? expected = null)
        {
            Wire.Require(position < stages.Length, "missingStage");

            string[] row = stages[position++];

            Wire.Require(row.Length == (name == "settlement" ? 6 : 5) && row[1] == name && row[2] == attempt
                && row[3] == round.ToString(CultureInfo.InvariantCulture) && (expected == null || row[^1] == expected), "stage");

            if (name == "settlement") Wire.Require(row[4] == (expected == "reserved" ? "1" : "0"), "eligibility");

            return row[^1];
        }

        for (int n = 0; n < rounds; n++)
        {
            string proposal = "consumed";

            if (n != 1 || !consumed)
            {
                proposal = Take(n, "proposal");

                Wire.Require((proposal == "notOffered") == (independent || firstOnly && n > 0), "declarationLifetime");

                Take(n, "input", proposal switch
                {
                    "authored" => "bound",
                    "inputUnavailable" => "unavailable",
                    _ => "notRequested",
                });
            }

            if (n == 0 && consumed)
            {
                Wire.Require(proposal == "authored", "authorship");

                Take(n, "settlement", "reserved");

                Take(n, "guard", "passed");

                Take(n, "handoff", "consumed");

                Take(n, "dispatch", "confirmed");

                continue;
            }

            string outcome = proposal == "authored" ? "guardMiss" : proposal;

            Take(n, "settlement", outcome);

            Take(n, "guard", proposal == "authored" ? "missed" : "notRequested");

            int i = consumed ? n - 1 : n;

            string[] row = fallback[i];

            string author = completions[i]!["modelCallId"].Text();

            Wire.Require(row is ["Metamagic", "callback", _, "fallback", _, _] && Transport.ValidId(row[2]) && seen.Add(row[2])
                && row[4] == $"{work}|{attempt}|{revision}|{author}|{n + 1}" && row[5] == outcome
                && outcome is "guardMiss" or "retained" or "consumed" or "absent" or "notOffered" or "inputUnavailable", "fallback");
        }

        Wire.Require(position == stages.Length, "unexpectedStage");

        return attempt;
    }
}
