using RetroDownfall.Arcanum.Core.Intelligence;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicDisposition;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicOperation;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class MetamagicAccessTests
{
    private static readonly MetamagicAccess Local = new(ArcanumExecutionSurface.SessionBackedOperatorTurn,
        LocalActor: true, Delegated: false, Protected: false, RestrictedWorkspace: false,
        WorkCurrent: true, ClaimCurrent: true, ReadAvailable: true, CheckAvailable: true);

    [Fact]
    public void Each_native_operation_requires_its_own_authority()
    {
        var readOnly = Local with { CheckAvailable = false };

        Assert.Equal(Eligible, readOnly.Decide(Read));

        Assert.Equal(Eligible, readOnly.Decide(History));

        Assert.Equal(DeniedOperation, readOnly.Decide(WorkspaceCheck));

        var revoked = Local with { ReadAvailable = false };

        Assert.Equal(DeniedOperation, revoked.Decide(Read));

        Assert.Equal(Eligible, revoked.Decide(WorkspaceCheck));

        Assert.Equal(DeniedOperation, Local.Decide((MetamagicOperation)255));
    }

    [Fact]
    public void First_turn_requires_an_authenticated_local_session_and_cannot_acquire_build_rights()
    {
        var first = Local with { Surface = ArcanumExecutionSurface.StatelessOperatorTurn };

        Assert.Equal(UnsupportedRequest, first.Decide(Read));

        Assert.Equal(UnsupportedRequest, first.Decide(History));

        var claimed = first with { LocalSessionCreated = true };

        Assert.Equal(Eligible, claimed.Decide(Read));

        Assert.Equal(Eligible, claimed.Decide(History));

        Assert.Equal(UnsupportedRequest, claimed.Decide(WorkspaceCheck));

        Assert.Equal(UnsupportedRequest, (claimed with { Surface = ArcanumExecutionSurface.InternalBackground }).Decide(Read));

        Assert.Equal(StalePrerequisite, (claimed with { ClaimCurrent = false }).Decide(Read));

        Assert.Equal(StalePrerequisite, (claimed with { WorkCurrent = false }).Decide(Read));

        Assert.Equal(DeniedOperation, (claimed with { ReadAvailable = false }).Decide(Read));

        Assert.Equal(DeniedOperation, (claimed with { Protected = true }).Decide(Read));

        Assert.Equal(DeniedOperation, (claimed with { RestrictedWorkspace = true }).Decide(Read));

        Assert.Equal(DeniedOperation, (claimed with { Delegated = true }).Decide(Read));
    }

    [Fact]
    public void Scoped_inputs_and_current_ownership_are_required_on_every_pass()
    {
        foreach (var operation in new[] { Read, WorkspaceCheck, History })
        {
            Assert.Equal(DeniedOperation, (Local with { Delegated = true }).Decide(operation));

            Assert.Equal(DeniedOperation, (Local with { Protected = true }).Decide(operation));

            Assert.Equal(DeniedOperation, (Local with { RestrictedWorkspace = true }).Decide(operation));

            Assert.Equal(UnsupportedRequest, (Local with { Surface = null }).Decide(operation));

            Assert.Equal(UnsupportedRequest, (Local with { LocalActor = false }).Decide(operation));

            Assert.Equal(StalePrerequisite, (Local with { WorkCurrent = false }).Decide(operation));

            Assert.Equal(StalePrerequisite, (Local with { ClaimCurrent = false }).Decide(operation));
        }
    }
}
