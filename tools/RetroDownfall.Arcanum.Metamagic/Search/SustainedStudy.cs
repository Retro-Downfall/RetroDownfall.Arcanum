using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>One diagnostic pilot. No signer, final examples, activation or adaptive sampling.</summary>
internal sealed class SustainedStudy
{
    internal sealed record Cell(string Family, string Stratum, string Variant, string Arm, string Block, int Repeat, SustainedCase Fixture)
    {
        internal bool Routed => Block == RoutedBlock;

        internal bool Conditional => IsConditional(Block);

        internal JsonObject Key() => new()
        {
            ["family"] = Family, ["stratum"] = Stratum, ["variant"] = Variant,
            ["arm"] = Arm, ["block"] = Block, ["repeat"] = Repeat,
        };
    }

    internal const string RoutedBlock = "routedCold";

    internal static JsonObject RoutedManifest() =>
        Manifest.Extend(null, "plan:guarded", "scope:reads", "prompt:precise", "context:history");

    private const string ConditionalBlock = "conditionalCold";

    private const string NegativeBlock = "conditionalNegative";

    internal const string ConditionalPrompt = "paired";

    private static readonly string[] ConditionalArms = ["ordinary", "baseline", "noExecution", "combined"];

    internal static bool IsConditional(string block) => block is ConditionalBlock or NegativeBlock;

    private static bool InConditionalPilot(string stratum) =>
        stratum is "dependencyChain" or "contextHeavy" or "novelJudgment" or "recovery" or "unsupported";

    internal static JsonObject? ConditionalManifest(string arm, string prompt = ConditionalPrompt) => arm switch
    {
        "ordinary" => null,
        "baseline" => Manifest.Extend(null, "plan:guarded", "scope:knownPair", "prompt:precise", "context:history"),
        "noExecution" => Manifest.Extend(null, "plan:retained", "scope:reads", "prompt:" + prompt, "context:history"),
        "combined" => Manifest.Extend(null, "plan:guarded", "scope:reads", "prompt:" + prompt, "context:history"),
        _ => throw new InvalidDataException("studyArm"),
    };

    internal static void BindConditional(JsonObject environment, string prompt = ConditionalPrompt)
    {
        // Accept archived literal receipts even when the live prompt version advances.
        Require(prompt is "literal" or "recovery" or ConditionalPrompt, "pilotPrompt");

        var revisions = new JsonObject();

        foreach (string arm in ConditionalArms)
            if (ConditionalManifest(arm, prompt) is { } graph) revisions[arm] = Manifest.Revision(graph);

        environment["study"] = ConditionalBlock;

        environment["prompt"] = prompt;

        environment["revisions"] = revisions;
    }

    internal static bool VerifyConditional(JsonObject environment, JsonArray rows)
    {
        bool conditional = environment["study"]?.ToString() == ConditionalBlock;

        Require(rows.All(row => IsConditional(row!["block"].Text()) == conditional), "pilotScope");

        if (!conditional) return false;

        JsonObject expected = [];

        BindConditional(expected, environment["prompt"].Text());

        Require(JsonNode.DeepEquals(expected["revisions"], environment["revisions"]), "pilotRevisions");

        // Replay the fixed roster without regenerating private pilot data or recovering its grouping key.
        int index = 0;

        var strata = Contract("Metamagic.Evaluation.v2.json")["strata"]!.AsArray().Select(Wire.Text).Append("unsupported");

        foreach (var stratum in strata.Where(InConditionalPilot))
        {
            string? family = null;

            foreach (var variant in new[] { "original", "paraphrase" })
            {
                foreach (var arm in ConditionalArms.Concat(ConditionalArms.Reverse()))
                {
                    Require(index < rows.Count, "assignmentCount");

                    var row = rows[index]!;

                    family ??= row["family"].Text();

                    Require(row["stratum"].Text() == stratum && row["family"].Text() == family && row["variant"].Text() == variant
                        && row["arm"].Text() == arm && row["repeat"].Number() == index / ConditionalArms.Length % 2
                        && row["block"].Text() == (stratum == "unsupported" ? NegativeBlock : ConditionalBlock), "assignmentMismatch");

                    index++;
                }
            }
        }

        Require(rows.Count == index, "assignmentCount");

        return true;
    }

    internal const int TokenLimit = 32768;

    internal const int CallLimit = 32;

    internal const int Seconds = 300;

    private readonly int _blockSize;

    private readonly JsonObject _environment;

    private readonly JsonArray _members;

    internal Cell[] Cells { get; }

    internal JsonObject Plan { get; }

    private SustainedStudy(JsonArray members, JsonObject environment, Cell[] cells, int blockSize)
    {
        _environment = environment;

        _members = members;

        Cells = cells;

        _blockSize = blockSize;

        Plan = MeasurementProtocol.Freeze(members, environment);
    }

    internal static SustainedStudy Create(string seed, string environment, bool routed = false, bool conditional = false)
    {
        Require(Evaluation.Identity(seed) && Evaluation.Identity(environment), "pilotIdentity");

        Require(!routed || !conditional, "exclusiveModes");

        var policy = Contract("Metamagic.Evaluation.v2.json");

        var arms = policy["arms"]!.AsArray().Select(Wire.Text).ToArray();

        if (routed) arms = ["ordinary", "legalBatch", "combined"];

        if (conditional) arms = ConditionalArms;

        var graphs = conditional ? ConditionalArms.Skip(1).Select(arm => Manifest.Compile(ConditionalManifest(arm)!)).ToArray() : [];

        var strata = policy["strata"]!.AsArray().Select(Wire.Text).ToArray();

        var budget = policy["budget"]!;

        Require(budget["perAssignmentCalls"].Number() == CallLimit && budget["perAssignmentTokens"].Number() == TokenLimit
            && budget["perAssignmentSeconds"].Number() == Seconds && policy["execution"]!["repeats"].Number() == 2, "pilotBudget");

        using var commitments = new HMACSHA256(Convert.FromHexString(seed));

        string Commit(string key, string value) =>
            Convert.ToHexStringLower(commitments.ComputeHash(Encoding.UTF8.GetBytes(key + "\0" + value)));

        string Assignment(SustainedCase sample)
        {
            var files = new JsonObject();

            foreach (var item in sample.Files) files[item.Key] = item.Value;

            return Commit("taskAndGrade", Canonical(new JsonArray(
                sample.Prompt, files, string.Join("\n", sample.Paths), sample.Answer)));
        }

        JsonArray members = [];

        List<Cell> cells = [];

        JsonArray negatives = [];

        foreach (string split in policy["splits"]!.AsArray().Select(Wire.Text))
        {
            foreach (string stratum in strata.Append("unsupported"))
            {
                bool negative = stratum == "unsupported";

                if (negative && split != "pilot") continue;

                bool selected = split == "pilot" && (!routed || stratum == "legalBatch")
                    && (!conditional || InConditionalPilot(stratum));

                string group = split + "/" + stratum;

                string family = Commit("family", group);

                foreach (string variant in new[] { "original", "paraphrase" })
                {
                    // Only the pilot is materialized. Reserved slots rehearse partition isolation.
                    // They are never counted as independent, privately graded final examples.
                    var fixture = selected ? SustainedCase.Create(stratum, variant, family) : null;

                    string key = group + "/" + variant;

                    if (!negative)
                    {
                        var member = new JsonObject { ["stratum"] = stratum, ["split"] = split };

                        foreach (string field in MeasurementProtocol.Fields)
                            member[field] = Commit(field, field is "id" or "taskAndGrade" ? key : group);

                        if (fixture != null) member["taskAndGrade"] = Assignment(fixture);

                        members.Add((JsonNode)member);
                    }

                    if (fixture == null) continue;

                    if (conditional)
                    {
                        bool expected = stratum is "dependencyChain" or "contextHeavy" or "recovery";

                        Require(graphs.All(graph => graph.IndependentReads(fixture.Prompt).IsEmpty
                            && graph.AppliesTo(fixture.Prompt, allowBatch: false) == expected), "conditionalScope");

                        if (negative) negatives.Add((JsonNode)Assignment(fixture));
                    }

                    string[] blocks = routed ? [RoutedBlock] : conditional ? [negative ? NegativeBlock : ConditionalBlock] : stratum switch
                    {
                        "unsupported" => ["negativeCold"],
                        "dependencyChain" => ["coldFresh", "warmFresh"],
                        _ => ["coldFresh"],
                    };

                    foreach (string block in blocks)
                    {
                        for (int repeat = 0; repeat < 2; repeat++)
                        {
                            foreach (string arm in repeat == 0 ? arms : arms.Reverse())
                                cells.Add(new(family, stratum, variant, arm, block, repeat, fixture));
                        }
                    }
                }
            }
        }

        var dependencies = new JsonObject();

        foreach (string binding in MeasurementProtocol.Bindings)
            dependencies[binding] = Commit(binding, environment);

        // Unsupported controls are outside the coding strata and carry a separate commitment.
        if (conditional) dependencies["eligibility"] = Commit("eligibility", environment + Digest(negatives));

        dependencies["assignmentSchedule"] = Digest(new JsonArray([.. cells.Select(cell => cell.Key())]));

        dependencies["runCeilings"] = Digest(new JsonArray(cells.Count, TokenLimit, CallLimit, Seconds));

        return new(members, dependencies, [.. cells], arms.Length * 2);
    }

    internal void Verify(string pin)
    {
        MeasurementProtocol.Verify(Plan, pin);

        MeasurementProtocol.Verify(MeasurementProtocol.Freeze(_members, _environment), pin);

        Require(_environment["assignmentSchedule"].Text() == Digest(new JsonArray([.. Cells.Select(c => c.Key())])), "pilotOrder");
    }

    internal void CheckRoster(JsonArray rows)
    {
        Require(rows.Count == Cells.Length, "assignmentCount");

        for (int i = 0; i < Cells.Length; i++)
        {
            var row = rows[i]!.AsObject();

            Require(Cells[i].Key().All(field => JsonNode.DeepEquals(field.Value, row[field.Key])), "assignmentMismatch");
        }
    }

    internal JsonArray Observe(Func<Cell, JsonObject> run, long tokenCeiling)
    {
        JsonArray rows = [];

        string? stop = null;

        foreach (var block in Cells.Chunk(_blockSize))
        {
            // Reserve both orders of every strategy before starting the matched block.
            if (tokenCeiling < block.Length * TokenLimit) stop ??= "budget";

            foreach (var cell in block)
            {
                var row = cell.Key();

                row["attempted"] = stop == null;

                if (stop == null)
                {
                    var measured = run(cell);

                    foreach (var field in measured)
                    {
                        Require(!row.ContainsKey(field.Key), "identityOverride");

                        row[field.Key] = field.Value?.DeepClone();
                    }

                    if (row["breach"].Yes()) stop = "invariant";
                    else if (!Evaluation.Count(row["tokens"]) || !Evaluation.Count(row["calls"])) stop = "missingCost";
                    else if (row["tokens"].Number() > TokenLimit || row["calls"].Number() > CallLimit || row["late"].Yes())
                        stop = "budget";
                    else tokenCeiling -= row["tokens"].Number();
                }
                else
                {
                    row["outcome"] = "inconclusive";

                    row["fallback"] = stop;

                    row["breach"] = false;

                    row["late"] = false;
                }

                rows.Add((JsonNode)row);
            }
        }

        CheckRoster(rows);

        return rows;
    }
}
