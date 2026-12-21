namespace RetroDownfall.Arcanum.Core.Intelligence;

/// <summary>
/// Pure eligibility check for the offline visual adapter. A match is never an authorization.
/// Only the owner can supply a settled receipt, an independent capture and the live handoff facts.
/// </summary>
internal static class MetamagicVisualGuard
{
    internal enum Operation { Unknown, EnterField, Confirm }

    internal enum Settlement { Unknown, Confirmed, Failed }

    internal enum Result { Abstain, Reconcile, Match }

    internal readonly record struct Scope(Guid Work, Guid Attempt, Guid Claim, Guid Tool, Guid Policy)
    {
        internal bool Complete => Work != Guid.Empty && Attempt != Guid.Empty && Claim != Guid.Empty
            && Tool != Guid.Empty && Policy != Guid.Empty;
    }

    // Device pixels relative to the viewport, whose origin is in desktop coordinates.
    internal readonly record struct Region(int X, int Y, int Width, int Height)
    {
        internal bool Inside(Region viewport) => X >= 0 && Y >= 0 && Width > 0 && Height > 0
            && Width <= viewport.Width && Height <= viewport.Height
            && X <= viewport.Width - Width && Y <= viewport.Height - Height;
    }

    internal readonly record struct Surface(Guid Application, Guid Window, Guid Focus, Region Viewport, int ScalePermille)
    {
        internal bool Complete => Application != Guid.Empty && Window != Guid.Empty && Focus != Guid.Empty
            && ScalePermille > 0 && Viewport.Width > 0 && Viewport.Height > 0;
    }

    internal readonly record struct Frame(Scope Owner, Surface Surface, long Sequence, long CapturedAt, bool Complete, bool Unobscured);

    internal readonly record struct Entry(Scope Owner, Guid Decision, Operation Kind, Region Target, int Slot, Guid Predecessor);

    internal readonly record struct Receipt(Scope Owner, Guid Id, int Slot, Settlement Status, long Sequence, long SettledAt);

    // Monotonic milliseconds and a strictly increasing capture sequence, scoped to one attempt.
    internal const long MaxAgeMs = 250;

    internal static Result Evaluate(Entry prepared, Entry observed, Receipt prior, Frame reference, Frame current,
        long now, bool authorized, ReadOnlySpan<byte> literal, ReadOnlySpan<byte> requested,
        ReadOnlySpan<byte> expectedPixels, ReadOnlySpan<byte> currentPixels)
    {
        if (prior.Status == Settlement.Unknown) return Result.Reconcile;

        if (!authorized || prior.Status != Settlement.Confirmed || prepared.Kind != Operation.EnterField
            || prepared != observed || !prepared.Owner.Complete || prepared.Owner != prior.Owner
            || prepared.Decision == Guid.Empty || prepared.Decision == prior.Id || prior.Id == Guid.Empty
            || prepared.Predecessor != prior.Id || prepared.Slot < 1 || prior.Slot != prepared.Slot - 1
            || literal.IsEmpty || !literal.SequenceEqual(requested)) return Result.Abstain;

        if (!prepared.Target.Inside(current.Surface.Viewport) || prior.Sequence <= 0
            || current.Sequence <= prior.Sequence || prior.SettledAt < 0 || current.CapturedAt < prior.SettledAt
            || now < prior.SettledAt || now - prior.SettledAt > MaxAgeMs) return Result.Abstain;

        return MatchesFrame(prepared.Owner, reference, current, now, expectedPixels, currentPixels)
            ? Result.Match : Result.Abstain;
    }

    internal static bool MatchesFrame(Scope owner, Frame reference, Frame current, long now,
        ReadOnlySpan<byte> expectedPixels, ReadOnlySpan<byte> currentPixels)
    {
        if (!owner.Complete || reference.Owner != owner || current.Owner != owner
            || !reference.Complete || !current.Complete || !reference.Unobscured || !current.Unobscured
            || !reference.Surface.Complete || reference.Surface != current.Surface
            || reference.Sequence <= 0 || current.Sequence <= reference.Sequence || reference.CapturedAt < 0
            || current.CapturedAt < reference.CapturedAt || now < current.CapturedAt
            || now - reference.CapturedAt > MaxAgeMs) return false;

        // One byte per pixel in this adapter. Compare the whole frame, including the area outside the target.
        var viewport = current.Surface.Viewport;

        return expectedPixels.Length == (long)viewport.Width * viewport.Height && expectedPixels.SequenceEqual(currentPixels);
    }
}
