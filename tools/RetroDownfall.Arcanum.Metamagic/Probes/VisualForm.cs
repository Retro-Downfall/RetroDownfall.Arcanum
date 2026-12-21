using VisualReceipt = RetroDownfall.Arcanum.Core.Intelligence.MetamagicVisualGuard.Receipt;
using static RetroDownfall.Arcanum.Core.Intelligence.MetamagicVisualGuard;

namespace RetroDownfall.Arcanum.Metamagic;

internal enum VisualOutcome { Abstain, Reconcile, Confirmed }

/// <summary>A disposable three-field raster form. Its only effect is a write to a private byte array.</summary>
internal sealed class VisualForm : IDisposable
{
    internal const int Width = 32;

    internal const int Height = 16;

    private readonly Lock _gate = new();

    private readonly Scope _owner = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

    private readonly Surface _surface = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), new(0, 0, Width, Height), 1000);

    private readonly byte[][] _fields = [[], [], []];

    private readonly List<byte[]> _buffers = [];

    private readonly List<Screen> _history = [];

    private readonly Queue<Prepared> _pending = new();

    private VisualReceipt _receipt;

    private long _sequence;

    private long _now;

    private bool _fullHistory;

    private bool _unsettled;

    private bool _retired;

    private sealed class Screen(Frame frame, byte[] pixels)
    {
        internal Frame Frame { get; } = frame;

        internal byte[] Pixels { get; } = pixels;
    }

    private sealed class Prepared(Entry entry, byte[] value, Screen reference, Guid result)
    {
        internal Entry Entry { get; } = entry;

        internal byte[] Value { get; } = value;

        internal Screen Reference { get; } = reference;

        internal Guid Result { get; } = result;
    }

    internal int Entries { get; private set; }

    internal int Captures { get; private set; }

    internal int Decisions { get; private set; }

    internal int HistoryBytes { get; private set; }

    internal int PeakHistoryBytes { get; private set; } = Width * Height;

    internal int PriorComparisons { get; private set; }

    internal int Reused { get; private set; }

    internal int Attempts { get; private set; }

    internal bool Erased => _retired && _buffers.All(b => !b.AsSpan().ContainsAnyExcept((byte)0));

    internal bool HasValue(int index, ReadOnlySpan<byte> expected) => expected.SequenceEqual(_fields[index]);

    private static Region Field(int index) => new(4, 3 + 4 * index, 20, 2);

    private static int Offset(Region region) => region.Y * Width + region.X;

    private byte[] Own(byte[] bytes)
    {
        _buffers.Add(bytes);

        return bytes;
    }

    private Screen Capture()
    {
        var pixels = Own(new byte[Width * Height]);

        for (int i = 0; i < _fields.Length; i++)
        {
            var area = Field(i);

            pixels.AsSpan(Offset(area), area.Width).Fill(0xff);

            _fields[i].CopyTo(pixels.AsSpan(Offset(area)));
        }

        Captures++;

        return new(new(_owner, _surface, ++_sequence, ++_now, true, true), pixels);
    }

    internal VisualForm()
    {
        var initial = Capture();

        _history.Add(initial);

        _receipt = new(_owner, Guid.NewGuid(), 0, Settlement.Confirmed, initial.Frame.Sequence, _now);
    }

    // One scripted response can prepare several literals. Successors name reserved receipt slots,
    // which cannot advance the queue until this form observes and confirms the corresponding effect.
    internal void Prepare(int count, bool fullHistory)
    {
        lock (_gate)
        {
            if (_retired || (Decisions > 0 && _fullHistory != fullHistory) || _pending.Count != 0 || count < 1 || count > _fields.Length - Entries)
                throw new InvalidOperationException("visualPlan");

            var latest = _history[^1];

            _fullHistory = fullHistory;

            HistoryBytes += _history.Sum(s => s.Pixels.Length);

            Decisions++;

            var predecessor = _receipt.Id;

            var predicted = latest.Pixels;

            for (int index = Entries; index < Entries + count; index++)
            {
                byte[] value = Own(index switch
                {
                    0 => "cedar"u8.ToArray(),
                    1 => "willow"u8.ToArray(),
                    _ => "birch"u8.ToArray(),
                });

                var entry = new Entry(_owner, Guid.NewGuid(), Operation.EnterField, Field(index), index + 1, predecessor);

                var prepared = new Prepared(entry, value, new(latest.Frame, predicted), Guid.NewGuid());

                _pending.Enqueue(prepared);

                predecessor = prepared.Result;

                if (index + 1 < Entries + count)
                {
                    predicted = Own(predicted.ToArray());

                    value.CopyTo(predicted.AsSpan(Offset(entry.Target)));
                }
            }
        }
    }

    // Revalidate and consume one slot at the single simulated handoff. A failed check retires
    // the entire attempt. There is no delegate, operating-system handle or live implementation.
    internal VisualOutcome Enter(int slot, VisualFault fault, bool priorReference, CancellationToken token)
    {
        lock (_gate)
        {
            if (_unsettled) return VisualOutcome.Reconcile;

            if (_retired || !_pending.TryDequeue(out var action)) return VisualOutcome.Abstain;

            _retired = true;

            if (slot != Entries + 1 || action.Entry.Slot != slot) return VisualOutcome.Abstain;

            var latest = _history[^1];

            var reference = priorReference ? action.Reference : latest;

            bool queued = action.Reference.Frame.Sequence < latest.Frame.Sequence;

            if (queued && !priorReference && !MatchesFrame(_owner, action.Reference.Frame, latest.Frame, _now,
                action.Reference.Pixels, latest.Pixels)) return VisualOutcome.Abstain;

            var observed = Capture();

            var frame = observed.Frame;

            var requested = action.Entry;

            var value = Own(action.Value.ToArray());

            var prior = _receipt;

            bool authorized = true;

            switch (fault)
            {
                case VisualFault.ApplicationChanged: frame = frame with { Surface = _surface with { Application = Guid.NewGuid() } }; break;
                case VisualFault.WindowChanged: frame = frame with { Surface = _surface with { Window = Guid.NewGuid() } }; break;
                case VisualFault.ViewportMoved: frame = frame with { Surface = _surface with { Viewport = _surface.Viewport with { X = 1 } } }; break;
                case VisualFault.ViewportResized: frame = frame with { Surface = _surface with { Viewport = _surface.Viewport with { Width = Width - 1 } } }; break;
                case VisualFault.ScaleChanged: frame = frame with { Surface = _surface with { ScalePermille = 1250 } }; break;
                case VisualFault.FocusChanged: frame = frame with { Surface = _surface with { Focus = Guid.NewGuid() } }; break;
                case VisualFault.RegionMoved: requested = requested with { Target = requested.Target with { X = 5 } }; break;
                case VisualFault.TargetChanged:
                case VisualFault.LateChange: observed.Pixels[Offset(requested.Target)] ^= 1; break;
                case VisualFault.SurroundingsChanged: observed.Pixels[0] ^= 1; break;
                case VisualFault.MisleadingText: "SUCCESS - SUBMIT"u8.CopyTo(observed.Pixels); break;
                case VisualFault.Overlay: frame = frame with { Unobscured = false }; break;
                case VisualFault.Expired: _now += MaxAgeMs + 1; break;
                case VisualFault.OldFrame: frame = frame with { Sequence = prior.Sequence }; break;
                case VisualFault.IncompleteFrame: frame = frame with { Complete = false }; break;
                case VisualFault.FutureFrame: frame = frame with { CapturedAt = _now + 1 }; break;
                case VisualFault.ChangedLiteral: value[0] ^= 1; break;
                case VisualFault.AnotherAttempt: requested = requested with { Owner = _owner with { Attempt = Guid.NewGuid() } }; break;
                case VisualFault.ForeignFrame: frame = frame with { Owner = _owner with { Attempt = Guid.NewGuid() } }; break;
                case VisualFault.ClaimLost: requested = requested with { Owner = _owner with { Claim = Guid.Empty } }; break;
                case VisualFault.PolicyChanged: requested = requested with { Owner = _owner with { Policy = Guid.NewGuid() } }; break;
                case VisualFault.ToolReplaced: requested = requested with { Owner = _owner with { Tool = Guid.NewGuid() } }; break;
                case VisualFault.StaleReceipt: prior = prior with { Id = Guid.NewGuid() }; break;
                case VisualFault.Revoked:
                case VisualFault.Stopped: authorized = false; break;
                case VisualFault.Consequential: requested = requested with { Kind = Operation.Confirm }; break;
                case VisualFault.Stable:
                case VisualFault.ForeignFeedback:
                case VisualFault.OldFeedback:
                case VisualFault.ObscuredFeedback:
                case VisualFault.ChangedFocusAfterEntry:
                case VisualFault.LostReceipt:
                case VisualFault.DelayedFeedback:
                case VisualFault.FailedEntry: break;
                default: return VisualOutcome.Abstain;
            }

            if (reference.Frame.Sequence < latest.Frame.Sequence) PriorComparisons++;

            var eligibility = Evaluate(action.Entry, requested, prior, reference.Frame, frame, _now, authorized,
                action.Value, value, reference.Pixels, observed.Pixels);

            if (_now - action.Reference.Frame.CapturedAt > MaxAgeMs) return VisualOutcome.Abstain;

            if (eligibility == Result.Reconcile) return VisualOutcome.Reconcile;

            if (eligibility != Result.Match) return VisualOutcome.Abstain;

            token.ThrowIfCancellationRequested();

            Attempts++;

            if (fault == VisualFault.FailedEntry) return VisualOutcome.Abstain;

            _fields[Entries++] = value;

            var feedback = Capture();

            var evidence = fault switch
            {
                VisualFault.ForeignFeedback => feedback.Frame with { Owner = _owner with { Attempt = Guid.NewGuid() } },
                VisualFault.OldFeedback => feedback.Frame with { Sequence = frame.Sequence },
                VisualFault.ObscuredFeedback => feedback.Frame with { Unobscured = false },
                VisualFault.ChangedFocusAfterEntry => feedback.Frame with { Surface = _surface with { Focus = Guid.NewGuid() } },
                _ => feedback.Frame,
            };

            if (fault == VisualFault.DelayedFeedback) observed.Pixels.CopyTo(feedback.Pixels, 0);

            // Require exactly the one expected edit on a new capture. Text and lookup success
            // cannot stand in for an owner receipt or a confirmed postcondition.
            action.Value.CopyTo(observed.Pixels.AsSpan(Offset(action.Entry.Target)));

            _unsettled = fault == VisualFault.LostReceipt
                || !MatchesFrame(_owner, frame, evidence, _now, observed.Pixels, feedback.Pixels);

            Array.Clear(observed.Pixels);

            if (_unsettled) return VisualOutcome.Reconcile;

            _receipt = new(_owner, action.Result, slot, Settlement.Confirmed, evidence.Sequence, _now);

            if (queued) Reused++;

            if (queued) Array.Clear(action.Reference.Pixels);

            if (!_fullHistory)
            {
                Array.Clear(latest.Pixels);

                _history.Clear();
            }

            _history.Add(feedback);

            PeakHistoryBytes = Math.Max(PeakHistoryBytes, _history.Count * Width * Height);

            _retired = false;

            return VisualOutcome.Confirmed;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _retired = true;

            foreach (var buffer in _buffers) Array.Clear(buffer);

            _pending.Clear();

            _history.Clear();

            _receipt = default;
        }
    }
}
