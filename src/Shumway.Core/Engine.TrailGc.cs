using System.Diagnostics;

namespace Shumway.Core;

/// <summary>Positions of the trails kept outside the activation, which a
/// compaction of the trails moves (ADR-016): a debugger's rewind marks.</summary>
public interface ITrailMarks
{
    /// <summary>Adds the marks taken in <paramref name="engine"/>, oldest
    /// first.</summary>
    void CollectMarks(Activation engine, List<Activation.MachineMark> into);

    /// <summary>The marks <see cref="CollectMarks"/> gave, in the same order,
    /// with their trail tops where they are now.</summary>
    void MarksMoved(Activation engine, List<Activation.MachineMark> moved);
}

/// <summary>
/// Compaction of the two trails at a collection (ADR-016). An entry is used
/// only by going back to one of the places an execution can go back to: a
/// choice point, a catch frame, a debugger's mark. Between two of them, of the
/// entries that restore one cell, attribute or global variable only the oldest
/// counts, and none counts for a cell younger than the place. A cut drops
/// what it leaves with no use (<see cref="CompactTrails"/>), but deterministic
/// code writes over the same place with no cut that sees it: without this a
/// loop on <c>b_setval/2</c> kept every value it ever wrote.
/// </summary>
public sealed partial class Activation
{
    // Where execution can go back to, and which record holds the position.
    private struct TrailBound
    {
        public int Binding, Extra, HeapTop;
        public int At;   // a choice point's stack address, a frame's or a mark's index
    }

    // Set when a trail had to grow, and answered at the next safe point: a
    // loop that fills the trails and no heap reaches no collection.
    private bool _trailsGrew;

    // Not worth a safe point of its own below this many entries.
    private const int TrailCompactionFloor = 4096;

    // In an object of their own: a reference field more in the activation moves
    // the fields every instruction reads.
    private sealed class TrailGcState
    {
        public int[] Cps = new int[64];
        public List<MachineMark>? Marks;
        public Dictionary<ulong, int>? Seen;
        public readonly List<IExternalTrailTarget> Targets = new();
        // A loop that fills a trail again and again goes between two sizes: the
        // array it leaves is kept for the next turn, or each one allocates both.
        // Past the limit the memory counts more; the logs keep theirs up to it.
        public int[]? BindingSpare;
        public ExtraTrailEntry[]? ExtraSpare;
        public int Compactions;
    }

    private const int TrailSpareLimit = 4 * TrailCompactionFloor;

    private TrailGcState? _trailGc;

    private TrailGcState TrailGc => _trailGc ??= new();

    /// <summary>How many times the trails were compacted whole. Tests.</summary>
    public int TrailCompactions => _trailGc?.Compactions ?? 0;

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void NoteTrailGrowth(int length)
    {
        if (length <= TrailCompactionFloor) return;
        _trailsGrew = true;
        _safePointLimit = 0;
    }

    private void CompactGrownTrails()
    {
        _trailsGrew = false;
        CompactTrailsWhole();
        // A trail that emptied gives back what it grew, or each filling would
        // double it.
        if (_bindingTrail.Length > TrailCompactionFloor && _bindingTrailTop < _bindingTrail.Length / 4)
            Halve(ref _bindingTrail, ref TrailGc.BindingSpare, _bindingTrailTop);
        if (_extraTrail.Length > TrailCompactionFloor && _extraTrailTop < _extraTrail.Length / 4)
            Halve(ref _extraTrail, ref TrailGc.ExtraSpare, _extraTrailTop);
        ReleaseLogRoom(_attrTrailLog);
        if (_externalTrailLog is not null) ReleaseLogRoom(_externalTrailLog);
        if (TrailGc.Seen is { Count: > TrailCompactionFloor }) TrailGc.Seen = null;
    }

    private void Halve<T>(ref T[] trail, ref T[]? spare, int used)
    {
        int half = trail.Length / 2;
        if (!TakeSpare(ref trail, ref spare, half, used)) System.Array.Resize(ref trail, half);
    }

    // Moves the trail to its spare when that has the length asked for. The
    // array left is the spare next, but not under a memory limit, which counts
    // the buffers in use.
    private bool TakeSpare<T>(ref T[] trail, ref T[]? spare, int length, int used)
    {
        T[] left = trail;
        bool taken = spare is not null && spare.Length == length;
        if (taken)
        {
            System.Array.Copy(left, spare!, used);
            trail = spare!;
        }
        spare = _memoryLimit == 0 && left.Length <= TrailSpareLimit ? left : null;
        return taken;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void GrowBindingTrail(ref int[] trail, int top, int extra, int maxSize, string name)
    {
        if (top + extra > 2 * trail.Length || !TakeSpare(ref trail, ref TrailGc.BindingSpare, 2 * trail.Length, top))
            GrowIfNeeded(ref trail, top, extra, maxSize, name);
        NoteTrailGrowth(trail.Length);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void GrowExtraTrail(ref ExtraTrailEntry[] trail, int top, int extra, int maxSize, string name)
    {
        if (top + extra > 2 * trail.Length || !TakeSpare(ref trail, ref TrailGc.ExtraSpare, 2 * trail.Length, top))
            GrowIfNeeded(ref trail, top, extra, maxSize, name);
        NoteTrailGrowth(trail.Length);
    }

    private static void ReleaseLogRoom<T>(List<T> log)
    {
        if (log.Capacity > TrailSpareLimit && log.Count < log.Capacity / 4)
            log.Capacity = log.Capacity / 2;
    }

    /// <summary>Drops the entries of both trails that nothing execution can go
    /// back to would miss. Only at a safe point where a collection may run:
    /// it moves positions, and a position in a C# or IL local would be left
    /// behind.</summary>
    private void CompactTrailsWhole()
    {
        if (_extraTrailTop == 0 && _bindingTrailTop == 0) return;
        var state = TrailGc;
        state.Compactions++;

        int cps = 0;
        int[] cpAt = state.Cps;
        for (int b = _b; b >= 0;)
        {
            if (cps == cpAt.Length)
            {
                System.Array.Resize(ref state.Cps, cps * 2);
                cpAt = state.Cps;
            }
            cpAt[cps++] = b;
            int previous = (int)_stack[b + CpBOffset((int)_stack[b + CpArityOffset].Data)].Data;
            if (previous >= b) break;
            b = previous;
        }
        var marksOf = Debug as ITrailMarks;
        List<MachineMark>? marks = null;
        if (marksOf is not null)
        {
            marks = state.Marks ??= new();
            marks.Clear();
            marksOf.CollectMarks(this, marks);
        }

        var walk = new TrailWalk { Segment = 1 };
        state.Seen?.Clear();
        state.Targets.Clear();
        int cp = cps - 1, frame = 0, mark = 0;
        while (true)
        {
            // The oldest of the three next ones; each kind is in order.
            int kind = -1;
            TrailBound next = default;
            if (cp >= 0) { next = ChoicePointBound(cpAt[cp]); kind = 0; }
            if (frame < _catchFrames.Count && (kind < 0 || Before(FrameBound(frame), next)))
            {
                next = FrameBound(frame);
                kind = 1;
            }
            if (marks is not null && mark < marks.Count && (kind < 0 || Before(MarkBound(marks, mark), next)))
            {
                next = MarkBound(marks, mark);
                kind = 2;
            }
            if (kind < 0) break;

            CompactTrailsTo(ref walk, next.Binding, next.Extra);
            // A mark of what backtracking has undone since is past the tops,
            // and stays past them.
            int binding = next.Binding > _bindingTrailTop ? next.Binding : walk.BindingWrite;
            int extra = next.Extra > _extraTrailTop ? next.Extra : walk.ExtraWrite;
            if (kind == 0)
            {
                int arity = (int)_stack[next.At + CpArityOffset].Data;
                _stack[next.At + CpBindingTrailOffset(arity)] = Cell.RawInt(binding);
                _stack[next.At + CpExtraTrailOffset(arity)] = Cell.RawInt(extra);
                cp--;
            }
            else if (kind == 1)
            {
                CatchFrame f = _catchFrames[frame];
                f.SnapBindingTrailTop = binding;
                f.SnapExtraTrailTop = extra;
                _catchFrames[frame++] = f;
            }
            else
            {
                marks![mark] = marks[mark] with { BindingTrailTop = binding, ExtraTrailTop = extra };
                mark++;
            }
            if (next.HeapTop > walk.Floor) walk.Floor = next.HeapTop;
            walk.Segment++;
        }
        CompactTrailsTo(ref walk, _bindingTrailTop, _extraTrailTop);

        if (marksOf is not null) marksOf.MarksMoved(this, marks!);
        _bindingTrailTop = walk.BindingWrite;
        _extraTrailTop = walk.ExtraWrite;
        if (walk.AttrWrite < _attrTrailLog.Count)
            _attrTrailLog.RemoveRange(walk.AttrWrite, _attrTrailLog.Count - walk.AttrWrite);
        if (_externalTrailLog is { } log && walk.ExternalWrite < log.Count)
            log.RemoveRange(walk.ExternalWrite, log.Count - walk.ExternalWrite);
        // Positions of the last cut's compaction: the next one starts over.
        _compactBarrier = -2;
        state.Targets.Clear();
    }

    private static bool Before(in TrailBound a, in TrailBound b)
        => a.Extra != b.Extra ? a.Extra < b.Extra : a.Binding < b.Binding;

    private TrailBound ChoicePointBound(int b)
    {
        int arity = (int)_stack[b + CpArityOffset].Data;
        return new TrailBound
        {
            Binding = (int)_stack[b + CpBindingTrailOffset(arity)].Data,
            Extra = (int)_stack[b + CpExtraTrailOffset(arity)].Data,
            HeapTop = (int)_stack[b + CpHeapTopOffset(arity)].Data,
            At = b,
        };
    }

    private TrailBound FrameBound(int i)
    {
        CatchFrame f = _catchFrames[i];
        return new TrailBound
        {
            Binding = f.SnapBindingTrailTop,
            Extra = f.SnapExtraTrailTop,
            HeapTop = f.SnapHeapTop,
            At = i,
        };
    }

    private static TrailBound MarkBound(List<MachineMark> marks, int i)
    {
        MachineMark m = marks[i];
        return new TrailBound
        {
            Binding = m.BindingTrailTop,
            Extra = m.ExtraTrailTop,
            HeapTop = m.HeapTop,
            At = i,
        };
    }

    private struct TrailWalk
    {
        public int BindingRead, BindingWrite, ExtraRead, ExtraWrite;
        // The logs keep one record per entry kept, in the entries' order.
        public int AttrWrite, ExternalWrite;
        // The heap top of the last place execution can go back to: a younger
        // cell is gone when it does.
        public int Floor;
        public int Segment;
        // What FirstInSegment was asked for last; the segments start at 1.
        public ulong Last;
        public int LastSegment;
    }

    private void CompactTrailsTo(ref TrailWalk w, int bindingEnd, int extraEnd)
    {
        if (bindingEnd > _bindingTrailTop) bindingEnd = _bindingTrailTop;
        if (extraEnd > _extraTrailTop) extraEnd = _extraTrailTop;
        bool several = extraEnd - w.ExtraRead > 1;
        for (; w.ExtraRead < extraEnd; w.ExtraRead++)
        {
            ExtraTrailEntry entry = _extraTrail[w.ExtraRead];
            CompactBindingsTo(ref w, System.Math.Min(entry.BindingTrailMarker, bindingEnd));
            if (!KeepEntry(ref w, ref entry, several)) continue;
            entry.BindingTrailMarker = w.BindingWrite;
            if (entry.Type == TrailType.CatchFrame) MovedCatchRecord(entry, w.ExtraWrite);
            _extraTrail[w.ExtraWrite++] = entry;
        }
        CompactBindingsTo(ref w, bindingEnd);
    }

    private void CompactBindingsTo(ref TrailWalk w, int end)
    {
        while (w.BindingRead < end)
        {
            int address = _bindingTrail[w.BindingRead++];
            if (address < w.Floor) _bindingTrail[w.BindingWrite++] = address;
        }
    }

    private bool KeepEntry(ref TrailWalk w, ref ExtraTrailEntry entry, bool several)
    {
        switch (entry.Type)
        {
            case TrailType.ValueChange:
                if (entry.HeapIdx >= w.Floor)
                {
                    if (AttrRecordTotal > 0) DropDeadAttrRecord(entry.HeapIdx);
                    return false;
                }
                return !several || FirstInSegment(ref w, (ulong)(uint)entry.HeapIdx << 2);
            case TrailType.AttrModify:
            {
                var record = _attrTrailLog[entry.HeapIdx];
                if (record.Home < 0 || record.Home >= w.Floor
                    || (several && !FirstInSegment(ref w,
                        (ulong)(uint)record.Home << 33 | (ulong)(uint)record.Module << 2 | 1)))
                    return false;
                System.Diagnostics.Debug.Assert(w.AttrWrite <= entry.HeapIdx);
                _attrTrailLog[w.AttrWrite] = record;
                AttrLogMirrorSet(w.AttrWrite, record.Home);
                entry.HeapIdx = w.AttrWrite++;
                return true;
            }
            case TrailType.MutableSet:
            {
                var log = _externalTrailLog!;
                var record = log[entry.HeapIdx];
                if (several)
                {
                    var targets = _trailGc!.Targets;
                    int target = targets.IndexOf(record.Target);
                    if (target < 0)
                    {
                        target = targets.Count;
                        targets.Add(record.Target);
                    }
                    if (!FirstInSegment(ref w, (ulong)(uint)target << 34 | (ulong)(uint)record.Key << 2 | 2))
                        return false;
                }
                System.Diagnostics.Debug.Assert(w.ExternalWrite <= entry.HeapIdx);
                log[w.ExternalWrite] = record;
                entry.HeapIdx = w.ExternalWrite++;
                return true;
            }
            case TrailType.RationalAlloc:
                // Going back empties the table down to the oldest one's size.
                return !several || FirstInSegment(ref w, 3);
            case TrailType.BigIntAlloc:
                return false;
            case TrailType.CatchFrame:
                return entry.OldValue.Data != CatchTrailReclaimed;
            default:
                return true;
        }
    }

    // Stamped with the segment and not cleared at each: there is one per
    // choice point.
    private bool FirstInSegment(ref TrailWalk w, ulong what)
    {
        // A loop writes one place again and again.
        if (what == w.Last && w.LastSegment == w.Segment) return false;
        w.Last = what;
        w.LastSegment = w.Segment;
        var seen = _trailGc!.Seen ??= new();
        if (seen.TryGetValue(what, out int segment) && segment == w.Segment) return false;
        seen[what] = w.Segment;
        return true;
    }
}
