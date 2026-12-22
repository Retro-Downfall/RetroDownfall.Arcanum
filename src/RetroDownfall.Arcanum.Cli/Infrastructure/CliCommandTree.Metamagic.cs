using System.CommandLine;
using System.CommandLine.Parsing;
using RetroDownfall.Arcanum.Cli.Commands;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Cli.Infrastructure;

internal static partial class CliCommandTree
{
    private static Command BuildMetamagic(IServiceProvider serviceProvider)
    {
        DeferredHandler<MetamagicCommands> handler = new(serviceProvider);

        Command root = new("metamagic", "Inspect or select a Wizard execution graph.");

        Command status = new("status", "Inspect the effective revision and generation.");

        status.SetAction((ParseResult _, CancellationToken ct) => handler.Value.Execute(null, ct));

        root.Add(status);

        foreach (var (action, description) in new[]
        {
            ("local", "Select the built-in guarded read sequence for eligible local Sessions."),
            ("activate", "Select an exact qualified revision for new work."),
            ("rollback", "Return new work to the previous eligible revision."),
            ("ordinary", "Select ordinary Wizard for new work."),
            ("revoke", "Revoke a qualification and erase its evidence."),
        })
        {
            Command command = new(action, description);

            Option<long> generation = new("--expected-generation") { Required = true, Description = "Generation reported by status." };

            Option<Guid> id = new("--command-id") { Required = true, Description = "Unique command ID. Reuse only for an exact retry." };

            Option<Guid> qualification = new("--qualification") { Required = true, Description = "Qualification ID reported by status." };

            command.Add(generation);

            command.Add(id);

            bool targeted = action is "activate" or "revoke";

            if (targeted) command.Add(qualification);

            command.SetAction((ParseResult result, CancellationToken ct) =>
                handler.Value.Execute(new MetamagicCommand(result.GetValue(id), result.GetValue(generation), action,
                    targeted ? result.GetValue(qualification) : null), ct));

            root.Add(command);
        }

        return root;
    }
}
