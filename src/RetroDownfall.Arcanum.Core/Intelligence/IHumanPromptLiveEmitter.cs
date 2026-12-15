using RetroDownfall.Arcanum.Core.Intelligence.Models;

namespace RetroDownfall.Arcanum.Core.Intelligence;

/// <summary>
/// Per-turn live channel for human-in-the-loop frames (<c>ask_human</c> and MCP elicitation).
/// Wired via <see cref="HumanPromptLiveEmitterAmbient"/> for the duration of an attended streaming turn.
/// </summary>
public interface IHumanPromptLiveEmitter
{
    /// <summary>Retires unanswered prompts for this execution without cancelling its tools.</summary>
    CancellationToken PromptRetirementToken => CancellationToken.None;

    /// <summary>Reserves a prompt in the turn that owns this live channel.</summary>
    Task<IHumanPromptReservation> ReservePromptAsync(IHumanPromptRegistry registry, CancellationToken cancellationToken) =>
        registry.CreateReservationAsync(cancellationToken);

    ValueTask EmitAsync(IntelligenceEvent evt, CancellationToken cancellationToken);
}
