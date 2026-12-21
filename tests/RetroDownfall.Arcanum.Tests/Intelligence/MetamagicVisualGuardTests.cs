using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicVisualGuard;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class MetamagicVisualGuardTests
{
    private static readonly Scope Owner = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    private static readonly Receipt Prior = new(Owner, Guid.NewGuid(), 1, Settlement.Confirmed, 2, 101);

    private static readonly Entry Prepared = new(Owner, Guid.NewGuid(), Operation.EnterField, new(1, 1, 1, 1), 2, Prior.Id);

    private static readonly Surface Display = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new(-10, -20, 2, 2), 1000);

    private static readonly Frame Reference = new(Owner, Display, 1, 100, true, true);

    private static readonly Frame Current = new(Owner, Display, 3, 102, true, true);

    [Fact]
    public void Matching_evidence_includes_the_freshness_boundary()
    {
        Assert.Equal(Result.Match, Check(now: 350));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void Any_pixel_change_withholds_the_match(int index)
    {
        byte[] changed = [1, 2, 3, 4];

        changed[index]++;

        Assert.Equal(Result.Abstain, Check(pixels: changed));
    }

    [Theory]
    [InlineData(nameof(Scope.Work))]
    [InlineData(nameof(Scope.Attempt))]
    [InlineData(nameof(Scope.Claim))]
    [InlineData(nameof(Scope.Tool))]
    [InlineData(nameof(Scope.Policy))]
    public void Each_owner_identity_must_be_present_and_match_the_entry_and_receipt(string member)
    {
        var other = ChangeOwner(member, Guid.NewGuid());

        var missing = ChangeOwner(member, Guid.Empty);

        Assert.Equal(Result.Abstain, Check(reference: Reference with { Owner = other }));

        Assert.Equal(Result.Abstain, Check(current: Current with { Owner = other }));

        Assert.Equal(Result.Abstain, Check(observed: Prepared with { Owner = other }));

        Assert.Equal(Result.Abstain, Check(prior: Prior with { Owner = other }));

        Assert.Equal(Result.Abstain, Check(prepared: Prepared with { Owner = missing }, prior: Prior with { Owner = missing },
            reference: Reference with { Owner = missing }, current: Current with { Owner = missing }));
    }

    [Fact]
    public void Decision_and_predecessor_ids_must_be_present_distinct_and_matched()
    {
        Assert.Equal(Result.Abstain, Check(prepared: Prepared with { Decision = Guid.Empty }));

        Assert.Equal(Result.Abstain, Check(prepared: Prepared with { Decision = Prior.Id }));

        Assert.Equal(Result.Abstain, Check(observed: Prepared with { Decision = Guid.NewGuid() }));

        Assert.Equal(Result.Abstain, Check(prepared: Prepared with { Predecessor = Guid.NewGuid() }));

        Assert.Equal(Result.Abstain, Check(prepared: Prepared with { Predecessor = Guid.Empty }, prior: Prior with { Id = Guid.Empty }));
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(2, 2)]
    [InlineData(0, -1)]
    [InlineData(int.MinValue, int.MaxValue)]
    public void Slots_must_form_a_nonnegative_adjacent_pair(int entrySlot, int receiptSlot)
    {
        Assert.Equal(Result.Abstain, Check(prepared: Prepared with { Slot = entrySlot }, prior: Prior with { Slot = receiptSlot }));
    }

    [Fact]
    public void Only_an_authorized_field_entry_with_the_exact_nonempty_literal_can_match()
    {
        Assert.Equal(Result.Abstain, Check(authorized: false));

        Assert.Equal(Result.Abstain, Check(prepared: Prepared with { Kind = Operation.Confirm }));

        Assert.Equal(Result.Abstain, Check(observed: Prepared with { Kind = Operation.Confirm }));

        Assert.Equal(Result.Abstain, Check(literal: [], requested: []));

        Assert.Equal(Result.Abstain, Check(requested: [1, 3]));
    }

    [Fact]
    public void Unsettled_and_missing_receipts_require_reconciliation()
    {
        Assert.Equal(Result.Reconcile, Check(prior: Prior with { Status = Settlement.Unknown }));

        Assert.Equal(Result.Reconcile, Check(prior: default(Receipt)));

        Assert.Equal(Result.Abstain, Check(prior: Prior with { Status = Settlement.Failed }));
    }

    [Fact]
    public void Both_frames_must_be_complete_unobscured_and_available()
    {
        Assert.Equal(Result.Abstain, Check(reference: default(Frame)));

        Assert.Equal(Result.Abstain, Check(reference: Reference with { Complete = false }));

        Assert.Equal(Result.Abstain, Check(current: Current with { Complete = false }));

        Assert.Equal(Result.Abstain, Check(reference: Reference with { Unobscured = false }));

        Assert.Equal(Result.Abstain, Check(current: Current with { Unobscured = false }));

        Assert.Equal(Result.Abstain, Check(expectedPixels: [], pixels: []));

        Assert.Equal(Result.Abstain, Check(pixels: [1, 2, 3]));
    }

    [Fact]
    public void Surface_and_observed_target_must_match_the_prepared_evidence()
    {
        Assert.Equal(Result.Abstain, Check(current: Current with { Surface = Display with { Application = Guid.NewGuid() } }));

        Assert.Equal(Result.Abstain, Check(current: Current with { Surface = Display with { Window = Guid.NewGuid() } }));

        Assert.Equal(Result.Abstain, Check(current: Current with { Surface = Display with { Focus = Guid.NewGuid() } }));

        Assert.Equal(Result.Abstain, Check(current: Current with { Surface = Display with { Viewport = new(-9, -20, 2, 2) } }));

        Assert.Equal(Result.Abstain, Check(current: Current with { Surface = Display with { ScalePermille = 1250 } }));

        Assert.Equal(Result.Abstain, Check(observed: Prepared with { Target = new(0, 1, 1, 1) }));

        Assert.Equal(Result.Abstain, Check(observed: Prepared with { Slot = 3 }));

        Assert.Equal(Result.Abstain, Check(observed: Prepared with { Predecessor = Guid.NewGuid() }));
    }

    [Theory]
    [InlineData(-1, 1, 1, 1)]
    [InlineData(1, -1, 1, 1)]
    [InlineData(1, 1, 0, 1)]
    [InlineData(1, 1, 1, -1)]
    [InlineData(int.MaxValue, 0, 2, 1)]
    [InlineData(0, int.MaxValue, 1, 2)]
    public void Target_must_fit_wholly_in_the_viewport(int x, int y, int width, int height)
    {
        Assert.Equal(Result.Abstain, Check(prepared: Prepared with { Target = new(x, y, width, height) }));
    }

    [Fact]
    public void Invalid_and_overflowing_viewport_sizes_cannot_match()
    {
        var invalidScale = Display with { ScalePermille = -1 };

        var invalidSize = Display with { Viewport = new(0, 0, -2, 2) };

        var large = Display with { Viewport = new(0, 0, 65536, 65536) };

        Assert.Equal(Result.Abstain, Check(reference: Reference with { Surface = invalidScale }, current: Current with { Surface = invalidScale }));

        Assert.Equal(Result.Abstain, Check(reference: Reference with { Surface = invalidSize }, current: Current with { Surface = invalidSize }));

        Assert.Equal(Result.Abstain, Check(reference: Reference with { Surface = large }, current: Current with { Surface = large },
            expectedPixels: [], pixels: []));
    }

    [Fact]
    public void Current_capture_must_follow_both_the_reference_and_settlement()
    {
        Assert.Equal(Result.Abstain, Check(reference: Reference with { Sequence = Current.Sequence }));

        Assert.Equal(Result.Abstain, Check(current: Current with { Sequence = Prior.Sequence }));

        Assert.Equal(Result.Abstain, Check(reference: Reference with { CapturedAt = Current.CapturedAt + 1 }));

        Assert.Equal(Result.Abstain, Check(prior: Prior with { SettledAt = Current.CapturedAt + 1 }));
    }

    [Fact]
    public void Each_clock_and_sequence_must_be_valid_and_fresh()
    {
        Assert.Equal(Result.Abstain, Check(now: Current.CapturedAt - 1));

        Assert.Equal(Result.Abstain, Check(now: 351));

        Assert.Equal(Result.Abstain, Check(reference: Reference with { CapturedAt = 102 }, now: 352));

        Assert.Equal(Result.Abstain, Check(reference: Reference with { CapturedAt = long.MinValue }, now: 103));

        Assert.Equal(Result.Abstain, Check(prior: Prior with { SettledAt = long.MinValue }, now: 103));

        Assert.Equal(Result.Abstain, Check(reference: Reference with { Sequence = 0 }));

        Assert.Equal(Result.Abstain, Check(prior: Prior with { Sequence = -1 }));
    }

    private static Scope ChangeOwner(string member, Guid value) => member switch
    {
        nameof(Scope.Work) => Owner with { Work = value },
        nameof(Scope.Attempt) => Owner with { Attempt = value },
        nameof(Scope.Claim) => Owner with { Claim = value },
        nameof(Scope.Tool) => Owner with { Tool = value },
        nameof(Scope.Policy) => Owner with { Policy = value },
        _ => throw new ArgumentOutOfRangeException(nameof(member))
    };

    private static Result Check(Entry? prepared = null, Entry? observed = null, Receipt? prior = null,
        Frame? reference = null, Frame? current = null, long now = 103, bool authorized = true,
        byte[]? literal = null, byte[]? requested = null, byte[]? expectedPixels = null, byte[]? pixels = null) =>
        Evaluate(prepared ?? Prepared, observed ?? prepared ?? Prepared, prior ?? Prior, reference ?? Reference, current ?? Current,
            now, authorized, literal ?? [1, 2], requested ?? [1, 2], expectedPixels ?? [1, 2, 3, 4], pixels ?? [1, 2, 3, 4]);
}
