using RetroDownfall.Arcanum.Api.Serialization;
using RetroDownfall.Arcanum.Cli.Infrastructure;
using RetroDownfall.Arcanum.Cli.Services;
using RetroDownfall.Arcanum.Cli.UX;
using RetroDownfall.Arcanum.Core.Desktop;
using RetroDownfall.Arcanum.Core.Intelligence;

namespace RetroDownfall.Arcanum.Cli.Commands;

public sealed class MetamagicCommands(ArcanumApiClient client, IConsoleDispatcher dispatcher, IThemePalette themePalette)
{
    public async Task<int> Execute(MetamagicCommand? command, CancellationToken ct)
    {
        var result = await client.GetMetamagicStatusAsync(command, ct).ConfigureAwait(false);

        if (result.IsFailure)
        {
            CliErrorOutput.WriteMarkupLine(themePalette.ErrorMarkup(result.Error));

            return CliFailureExit.ExitCode(result.Error);
        }

        var status = result.Value;

        if (CliInvocationContext.Current.Json)
        {
            dispatcher.WriteJson(status, ArcanumJsonContext.Default.MetamagicStatus);
        }
        else
        {
            dispatcher.WritePayload($"Generation {status.Generation}  Active {status.EffectiveRevision}  Previous {status.PreviousRevision ?? "none"}  {status.Reason}");

            foreach (var item in status.Qualifications)
                dispatcher.WritePayload($"{item.Id:D}  {item.Revision ?? "unavailable"}  {item.Reason}");
        }

        return 0;
    }
}
