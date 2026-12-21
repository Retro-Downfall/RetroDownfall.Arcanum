using Microsoft.Extensions.AI;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

/// <summary>All provider work runs through Wizard. The proposer gets a closed menu and aggregate feedback.</summary>
internal static partial class Live
{
    private const string Instructions =
        "Choose one applicable graph edit to save provider calls and tokens while preserving task completion. " +
        "context compacts optional workspace context after tool use. guarded redirects a confirmed continuation " +
        "through guarded reuse with a fallback. combined composes both. " +
        "Output a JSON object with exactly one field \"choice\". Use an exact choice from choices or \"abstain\".";

    internal static JsonObject ProposerTurn(string model, JsonObject request)
    {
        var offered = request.Copy();

        offered["choices"] = new JsonArray([.. ArrayOf(request["choices"]).Where(c => c.Text() != "redirect").Select(c => c!.DeepClone())]);

        offered["capabilities"] = new JsonObject
        {
            ["native"] = "read_file", ["continuation"] = "conditional", ["workspaceRetrieval"] = false,
        };

        ChatMessage[] messages = [new(ChatRole.System, Instructions), new(ChatRole.User, Compact(offered))];

        var options = new ChatOptions { ModelId = model, Temperature = 0, Seed = 449, MaxOutputTokens = 64 };

        return new()
        {
            ["prompt"] = "", ["model"] = options.ModelId, ["disableMcpTools"] = true, ["skipSpellRouting"] = true,
            ["temperature"] = options.Temperature, ["seed"] = options.Seed, ["maxOutputTokens"] = options.MaxOutputTokens,
            ["reasoning"] = new JsonObject { ["effort"] = "none", ["output"] = "none" },
            ["statelessMessages"] = new JsonArray([.. messages.Select(m => new JsonObject { ["role"] = m.Role.Value, ["content"] = m.Text })]),
        };
    }

    internal static JsonObject Decode(string? text, JsonArray sends, JsonObject menu)
    {
        Require(sends.Count == 1, "proposalTransport");

        var attempt = Object(sends[0]);

        Require(!attempt["rejected"].Flag(), "proposalTransport");

        var usage = Send(Digest(menu), 0, "selection", attempt["usage"] as JsonObject);

        string? choice = null;

        try
        {
            if (text is not null && Parse(text) is { Count: 1 } fields) choice = Label(fields["choice"]);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException or InvalidDataException)
        {
            // Invalid model output still incurs the observed provider charge.
        }

        bool valid = attempt["status"].Number() == 200 && !attempt["unreadable"].Flag() && !attempt["refused"].Flag()
            && ArrayOf(attempt["reply_calls"]).Count == 0 && choice is not (null or "redirect")
            && ArrayOf(menu["choices"]).Any(c => c.Text() == choice);

        var proposal = Search.Proposal(valid ? new JsonArray(choice) : [], 1, usage["tokens"]?.Number(), null);

        if (!valid && choice != "abstain") proposal["invalid"] = true;

        return proposal;
    }

    internal static JsonObject ProposeEdits(JsonObject request)
    {
        var choices = new JsonArray();

        if (request["generation"].Number() == 1)
        {
            choices.Add((JsonNode)new JsonArray("plan:guarded", "prompt:hint"));

            choices.Add((JsonNode)new JsonArray("plan:guarded", "scope:knownPair", "prompt:conditional"));

            choices.Add((JsonNode)new JsonArray("plan:guarded", "scope:knownPair", "prompt:precise"));
        }
        else
        {
            var feedback = Objects(request["feedback"]).Where(r => r["revision"].Text() == request["parent"].Text()).ToArray();

            if (feedback is [var row] && (row["misses"]?.Number() > 0 || row["repeated"]?.Number() > 0))
            {
                if (request["manifest"]?["scope"]?.ToString() != "knownPair")
                    choices.Add((JsonNode)new JsonArray("scope:knownPair"));

                choices.Add((JsonNode)new JsonArray("plan:retained"));
            }
        }

        return Search.Proposal(choices, 0, 0, "0");
    }
}
