namespace RetroDownfall.Arcanum.Infrastructure.Security;

/// <summary>Optional progress for a scoped caller waiting on Campaign credential access.</summary>
internal sealed class CampaignRootIdentityReadProgress
{
    internal Func<CancellationToken, ValueTask>? OnCredentialWait { get; set; }
}
