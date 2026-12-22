namespace RetroDownfall.Arcanum.Core.Intelligence;

internal enum MetamagicOperation { Read, WorkspaceCheck, History }

internal enum MetamagicDisposition
{
    NoSelectedRevision,
    UnsupportedRequest,
    DeniedOperation,
    StalePrerequisite,
    Eligible,
    NoAuthoredPlan,
    ExecutedCallback,
}

/// <summary>Resolved facts for one attempt. Feature preferences confer no operation authority.</summary>
internal readonly record struct MetamagicAccess(
    ArcanumExecutionSurface? Surface, bool LocalActor, bool Delegated, bool Protected, bool RestrictedWorkspace,
    bool WorkCurrent, bool ClaimCurrent, bool ReadAvailable, bool CheckAvailable, bool LocalSessionCreated = false)
{
    internal MetamagicDisposition Decide(MetamagicOperation operation)
    {
        if (Delegated || Protected || RestrictedWorkspace) return MetamagicDisposition.DeniedOperation;

        bool firstRead = LocalSessionCreated && Surface == ArcanumExecutionSurface.StatelessOperatorTurn
            && operation is MetamagicOperation.Read or MetamagicOperation.History;

        if (!LocalActor || (Surface != ArcanumExecutionSurface.SessionBackedOperatorTurn && !firstRead))
            return MetamagicDisposition.UnsupportedRequest;

        if (!WorkCurrent || !ClaimCurrent) return MetamagicDisposition.StalePrerequisite;

        return operation switch
        {
            MetamagicOperation.Read or MetamagicOperation.History when ReadAvailable => MetamagicDisposition.Eligible,
            MetamagicOperation.WorkspaceCheck when CheckAvailable => MetamagicDisposition.Eligible,
            _ => MetamagicDisposition.DeniedOperation,
        };
    }
}
