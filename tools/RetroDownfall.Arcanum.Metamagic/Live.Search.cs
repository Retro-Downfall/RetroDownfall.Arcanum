using System.Xml;
using System.Text.Json.Nodes;
using static RetroDownfall.Arcanum.Metamagic.Evaluation;
using static RetroDownfall.Arcanum.Metamagic.Wire;

namespace RetroDownfall.Arcanum.Metamagic;

internal static partial class Live
{
    private static void Controls(string trx)
    {
        const string prefix = "RetroDownfall.Arcanum.Tests.";

        var expected = new HashSet<string>
        {
            prefix + "Intelligence.MetamagicSearchTests.Search_menu_is_closed_under_Core_compilation",
            prefix + "Api.MetamagicQualificationEndpointTests.Search_compacts_only_later_context_and_reuses_the_confirmed_action",
        };

        var seen = new HashSet<string>();

        using var stream = File.OpenRead(trx);

        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "UnitTestResult"
                && reader.GetAttribute("testName") is { } name && expected.Contains(name))
                Require(seen.Add(name) && reader.GetAttribute("outcome") == "Passed", "searchControls");
        }

        Require(seen.SetEquals(expected), "searchControls");
    }

    private static async Task<JsonObject> ProposeAsync(Prepared data, JsonObject request, Func<bool> fence, CancellationToken token)
    {
        var args = data.Args;

        var model = args.Required("model");

        var turn = ProposerTurn(model, request);

        using var fixture = new ReadFixture("proposer", []);

        var port = Transport.FreePort();

        await using var provider = await Ollama.StartAsync(args, token, 16384);

        Require(provider.Binary == data.Provider && provider.Version == data.Version && provider.Digest == data.Weights
            && Digest(new JsonArray(provider.Version, FileHash(provider.Binary))) == data.Plan["environment"]!["provider"].Text()
            && Transport.BinaryDigest(args.Required("executable")) == data.Plan["environment"]!["runtime"].Text(), "changedProvider");

        await using var proxy = await ProviderProxy.StartAsync(provider.Port, model, "unused", token, fence,
            ArrayOf(turn["statelessMessages"]), timeout: 180);

        var config = Transport.Configuration(proxy.Port, port, model, fixture.Workspace, 16384, "none");

        await using var host = await Transport.StartAsync(args.Required("executable"), fixture.Root, fixture.Profile, fixture.Workspace,
            port, "ordinary", config, token);

        var reply = await Transport.PayloadAsync(port, "/api/intelligence/ping", host.Key, token, turn, 180);

        await provider.VerifyAsync(token);

        return Decode(Label(reply["text"]), proxy.Sends, request);
    }

    internal static async Task<JsonObject> SearchAsync(CliOptions options, CancellationToken token)
    {
        var kind = options.Required("proposer");

        Require(kind is "fixture" or "model", "proposer");

        string state = options.Required("state");

        string trx = options.Required("trx"), checks = options.Required("checks");

        string before = FileHash(trx), native = FileHash(checks);

        Controls(trx);

        var data = await PrepareAsync(options, token);

        var required = ArrayOf(Policy()["invariants"]).Select(Wire.Text).ToArray();

        Require(Exact(data.Controls, required) && data.Controls.All(p => p.Value.Flag()), "missingControls");

        Require(FileHash(trx) == before && FileHash(checks) == native, "evidenceChanged");

        var plan = data.Plan;

        string pin = Digest(new JsonArray(kind, plan["environment"]!.DeepClone(), plan["policy"].Text(), Digest(Search.Catalogue()), before, native));

        return Receipt.Execute(state, pin, fence =>
        {
            var spec = Search.Freeze(plan);

            (JsonArray, JsonObject, string?) Observe(JsonObject assigned, int generation)
            {
                Require(JsonNode.DeepEquals(assigned, plan) && generation == 1, "pilotOnly");

                var (rows, _) = MeasureAsync(data, fence, token).GetAwaiter().GetResult();

                return (rows, data.Controls, null);
            }

            JsonObject Propose(JsonObject menu) => kind == "fixture" ? Search.Fixture(menu)
                : ProposeAsync(data, menu, fence, token).GetAwaiter().GetResult();

            var result = Search.Run(spec, Digest(spec), Propose, Observe, fence);

            result["proposer"] = kind;

            result["modelDigest"] = data.Weights;

            result["ollamaVersion"] = data.Version;

            result["protocol"] = plan.Copy();

            result["scriptedCheckCalls"] = data.ControlCalls;

            result["controls"] = data.Controls.Copy();

            return result;
        });
    }
}
