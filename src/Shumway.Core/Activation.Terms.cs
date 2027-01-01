using System.Collections.Generic;
using System.Numerics;

namespace Shumway.Core;

public sealed partial class Activation
{
    // ----- Auxiliary value tables -----

    /// <summary>
    /// Writes <paramref name="value"/> as a block on the heap (ADR-064: a header
    /// and its 60-bit limbs, see <see cref="Limbs"/>) and returns the bigint cell
    /// that references the header. Backtracking past the allocation and the heap
    /// collector reclaim the block like any other cells.
    ///
    /// <para>Values that fit in the 60-bit inline range collapse to <see cref="Cell.Int"/>.
    /// The runtime invariant is that a value in 60-bit range is always represented
    /// as <c>Tag.Int</c>, never <c>Tag.BigInt</c>; keeping the canonical form unique
    /// lets unification compare values by raw cell equality without crossing tag
    /// boundaries.</para>
    /// </summary>
    public Cell MakeBigInt(BigInteger value)
    {
        if (value >= Cell.MinInt60 && value <= Cell.MaxInt60)
            return Cell.Int((long)value);
        byte[] bytes;
        // .NET Framework computes values past the cap that .NET refuses, and
        // their bytes alone can exhaust memory: both are the resource error.
        try { bytes = Limbs.MagnitudeBytes(value); }
        catch (OutOfMemoryException) { throw TooBig(); }
        if (Limbs.BitLength(bytes) > Limbs.MaxBits) throw TooBig();
        int count = Limbs.CountFor(bytes);
        int idx = AllocateHeap(count + 1);
        _heap[idx] = Limbs.Header(count, value.Sign < 0);
        Limbs.FromBytes(bytes, _heap.AsSpan(idx + 1, count));
        return Cell.BigInt(idx);
    }

    // A big integer past Limbs.MaxBits: the catchable error the heap's own
    // exhaustion raises, so catch/3 can recover from it.
    private static PrologRuntimeException TooBig()
        => new("resource_error", "memory") { Origin = ErrorOrigin.Engine };

    /// <summary>The same for a value already in limbs (normalised, little-endian).
    /// <paramref name="limbs"/> may be a span over this heap: the block goes above
    /// the top, and a growth leaves the old array readable.</summary>
    public Cell MakeBigInt(ReadOnlySpan<Cell> limbs, bool negative)
    {
        if (Limbs.TryToLong(limbs, negative, out long v)) return Cell.Int(v);
        if (Limbs.BitLength(limbs) > Limbs.MaxBits) throw TooBig();
        int idx = AllocateHeap(limbs.Length + 1);
        _heap[idx] = Limbs.Header(limbs.Length, negative);
        limbs.CopyTo(_heap.AsSpan(idx + 1, limbs.Length));
        return Cell.BigInt(idx);
    }

    /// <summary>The block of a limb value times a limb-sized multiplier
    /// (below 2^60), computed straight into the heap: no scratch and no copy.
    /// A product in the inline range collapses to <see cref="Cell.Int"/>, the
    /// cells given back since nothing was allocated after them.</summary>
    public Cell MakeBigIntProduct(ReadOnlySpan<Cell> limbs, ulong scale, bool negative)
    {
        int cap = limbs.Length + 1;
        int idx = AllocateHeap(cap + 1);
        int n = Limbs.MulLimb(limbs, scale, _heap.AsSpan(idx + 1, cap));
        // The cells given back leave CellsAllocated too: lowering the top
        // without crediting _cellsReclaimed is what un-allocates them.
        if (Limbs.TryToLong(_heap.AsSpan(idx + 1, n), negative, out long v))
        {
            _heapTop = idx;
            return Cell.Int(v);
        }
        if (Limbs.BitLength(_heap.AsSpan(idx + 1, n)) > Limbs.MaxBits)
        {
            _heapTop = idx;
            throw TooBig();
        }
        _heapTop = idx + 1 + n;
        _heap[idx] = Limbs.Header(n, negative);
        return Cell.BigInt(idx);
    }

    /// <summary>Returns the value of a bigint cell's block as a <see cref="BigInteger"/>:
    /// a linear conversion, for the consumers that compute nothing hot on it.</summary>
    public BigInteger AsBigInt(Cell cell)
    {
        if (cell.Tag != Tag.BigInt)
            throw new InvalidOperationException($"Cell tag is {cell.Tag}, expected BigInt.");
        var limbs = BigIntLimbs(cell, out bool negative);
        return Limbs.ToBigInteger(limbs, negative);
    }

    /// <summary>The limbs of a bigint cell's block, in place on the heap, and its
    /// sign. The span is valid until the heap grows or a collection runs.</summary>
    public ReadOnlySpan<Cell> BigIntLimbs(Cell cell, out bool negative)
    {
        int h = cell.AsHeapIndex;
        Cell header = _heap[h];
        negative = Limbs.Negative(header);
        return _heap.AsSpan(h + 1, Limbs.Count(header));
    }

    /// <summary>Whether two bigint cells hold one value: the same block, or
    /// blocks of the same sign, count and limbs.</summary>
    public bool BigIntEquals(Cell a, Cell b)
    {
        if (a.Data == b.Data) return true;
        int ha = a.AsHeapIndex, hb = b.AsHeapIndex;
        Cell headerA = _heap[ha], headerB = _heap[hb];
        if (headerA.Data != headerB.Data) return false;
        int n = Limbs.Count(headerA);
        return Limbs.Equal(_heap.AsSpan(ha + 1, n), _heap.AsSpan(hb + 1, n));
    }

    /// <summary>
    /// Stores an exact rational and returns a cell for it (ADR-039). An integral
    /// value (reduced denominator 1) collapses to an integer cell — every
    /// <see cref="Tag.Rational"/> cell is a genuine fraction, so unification /
    /// equality never has to reconcile two representations of the same value.
    /// The side-table slot is trailed like a BigInteger, freed on backtrack.
    /// </summary>
    public Cell MakeRational(Rational value)
    {
        if (value.IsInteger) return MakeBigInt(value.Num);
        if (_memoryLimit > 0) ChargeRational(RationalBytes(value));
        int id = _rationalTable.Count;
        _rationalTable.Add(value);
        EnsureExtraTrailCapacity(1);
        Diagnostics.CommitTrace.Note(CellsAllocated,
            Diagnostics.CommitTrace.Kind.Trail,
            (int)TrailType.RationalAlloc, _extraTrailTop);
        _extraTrail[_extraTrailTop++] = new ExtraTrailEntry
        {
            Type = TrailType.RationalAlloc,
            HeapIdx = id,
            OldValue = default,
            BindingTrailMarker = _bindingTrailTop,
        };
        return Cell.Rational(id);
    }

    /// <summary>Convenience: build a rational from numerator/denominator
    /// (reduces + normalises sign; collapses to integer when integral).</summary>
    public Cell MakeRational(BigInteger num, BigInteger den)
        => MakeRational(Rational.Create(num, den));

    // Backtrackable external state (b_setval / Scryer bb_b_put): each trailed
    // write logs (target, key, old value) here; the ExtraTrail entry's HeapIdx
    // indexes this log, and unwinding invokes the target's restore. LIFO with
    // the extra trail, so truncation at the entry's index is exact.
    private List<(IExternalTrailTarget Target, int Key, Cell Old, bool Had)>? _externalTrailLog;

    /// <summary>Records a backtrackable external-state write: unwinding past
    /// this point calls <paramref name="target"/>.RestoreExternal with the
    /// captured previous value. The old value cell participates in heap GC
    /// (marked + relocated) so a compound previous value survives a mid-query
    /// collection.</summary>
    public void TrailExternal(IExternalTrailTarget target, int key, Cell oldValue, bool hadOldValue)
    {
        _externalTrailLog ??= new List<(IExternalTrailTarget, int, Cell, bool)>();
        int idx = _externalTrailLog.Count;
        _externalTrailLog.Add((target, key, oldValue, hadOldValue));
        EnsureExtraTrailCapacity(1);
        Diagnostics.CommitTrace.Note(CellsAllocated,
            Diagnostics.CommitTrace.Kind.Trail,
            (int)TrailType.MutableSet, _extraTrailTop);
        _extraTrail[_extraTrailTop++] = new ExtraTrailEntry
        {
            Type = TrailType.MutableSet,
            HeapIdx = idx,
            OldValue = default,
            BindingTrailMarker = _bindingTrailTop,
        };
    }

    // Heap-GC participation for the external trail log's old-value cells.
    internal void MarkExternalTrailRoots(Action<Cell> markReferents)
    {
        if (_externalTrailLog is null) return;
        foreach (var (_, _, old, had) in _externalTrailLog)
            if (had) markReferents(old);
    }

    internal void RelocateExternalTrail(Func<Cell, Cell> reloc)
    {
        if (_externalTrailLog is null) return;
        for (int i = 0; i < _externalTrailLog.Count; i++)
        {
            var e = _externalTrailLog[i];
            if (e.Had) _externalTrailLog[i] = (e.Target, e.Key, reloc(e.Old), e.Had);
        }
    }

    /// <summary>Returns the <see cref="Rational"/> referenced by a rational cell.</summary>
    public Rational AsRational(Cell cell)
    {
        if (cell.Tag != Tag.Rational)
            throw new InvalidOperationException($"Cell tag is {cell.Tag}, expected Rational.");
        return _rationalTable[cell.AsRationalId];
    }

    internal int RationalTableCount => _rationalTable.Count;

    /// <summary>Stores <paramref name="value"/> in the engine's foreign-object table and
    /// returns a foreign cell whose payload is its id. The value may be <c>null</c>.</summary>
    public Cell MakeForeign(object? value)
    {
        int id = _foreignTable.Count;
        _foreignTable.Add(value);
        return Cell.Foreign(id);
    }

    /// <summary>ADR-053: releases every foreign object the collector just
    /// disproved. <paramref name="live"/> is the per-collection bitmap the
    /// trace filled from the foreign cells it reached; an id outside it is
    /// named by nothing reachable.
    ///
    /// <para>Dead entries are nulled rather than removed, so every surviving
    /// id keeps meaning what it meant and no id is ever reused under a live
    /// reference. Only the tail is actually removed, and only while its last
    /// entry is dead -- which is the common append-then-die shape, and gives
    /// the slots back without moving anything.</para>
    ///
    /// <para>Judged by liveness, never by null-ness: <see cref="MakeForeign"/>
    /// accepts null, so a program can store one on purpose, and shrinking on
    /// null would drop a live id off the end and turn the next
    /// <see cref="AsForeign(Cell)"/> into an index-out-of-range thrown out of
    /// the engine.</para></summary>
    private void ForeignSweepUnmarked(bool[]? live)
        => SweepSideTable(_foreignTable, live);

    /// <summary>ADR-053: the same sweep over the rational side table. (Big
    /// integers left the side tables with ADR-064: a block on the heap is
    /// reclaimed by the collector and by backtracking like any other cells.)
    ///
    /// <para><see cref="TrailType.RationalAlloc"/> reclaims a slot when
    /// backtracking unwinds past the allocation, which covers a search and
    /// covers nothing else: a deterministic loop never backtracks, and that
    /// loop is what an embedded system spends its life in.</para>
    ///
    /// <para>Safer here than for the foreign table: a Rational id never
    /// escapes into a term (every use is an immediate lookup inside this
    /// class), so there is no analogue of the '$foreign'(N) round-trip to go
    /// stale when a tail slot is released.</para>
    ///
    /// <para>This does not disturb the trail contract. The unwind truncates
    /// only when the table is larger than the size it recorded, so a table
    /// the collector already shrank makes it a no-op.</para></summary>
    private void NumericSweepUnmarked(bool[]? ratLive)
    {
        SweepSideTable(_rationalTable, ratLive);
        if (_memoryLimit > 0) CountLiveRationals();
    }

    /// <summary>Releases every entry the collector disproved. Dead entries
    /// are reset to <c>default</c> rather than removed, so surviving ids
    /// stay positional and none is reused under a live reference -- null for
    /// a foreign object, zero for a big integer or rational, each of which
    /// drops the magnitude array that is the actual memory. Only the tail is
    /// removed, and only while its last entry is dead.
    ///
    /// <para>Judged by liveness, never by the stored value: a program can
    /// store a null foreign object or the integer zero on purpose, and
    /// shrinking on the value would drop a live id off the end and turn the
    /// next lookup into an index-out-of-range thrown out of the
    /// engine.</para></summary>
    private static void SweepSideTable<T>(List<T> table, bool[]? live)
    {
        int n = table.Count;
        if (n == 0) return;
        for (int i = 0; i < n; i++)
            if (!IsSideTableLive(live, i)) table[i] = default!;
        int top = n;
        while (top > 0 && !IsSideTableLive(live, top - 1)) top--;
        if (top < n) table.RemoveRange(top, n - top);
    }

    private static bool IsSideTableLive(bool[]? live, int id)
        => live is not null && id < live.Length && live[id];

    /// <summary>The foreign-table entry by raw id, or null when out of range. The
    /// debugger's attvar transplant reads a suspended activation's table with this to
    /// re-register the object on the evaluation activation (foreign ids are
    /// per-activation).</summary>
    public object? ForeignById(int id)
        => id >= 0 && id < _foreignTable.Count ? _foreignTable[id] : null;

    /// <summary>Returns the object referenced by a foreign cell (possibly <c>null</c>).</summary>
    public object? AsForeign(Cell cell)
    {
        if (cell.Tag != Tag.Foreign)
            throw new InvalidOperationException($"Cell tag is {cell.Tag}, expected Foreign.");
        return _foreignTable[cell.AsForeignId];
    }

    /// <summary>Typed accessor over <see cref="AsForeign(Cell)"/>. Casts to <typeparamref name="T"/>;
    /// returns <c>default</c> if the stored value is <c>null</c>.</summary>
    public T? AsForeign<T>(Cell cell) where T : class
    {
        object? value = AsForeign(cell);
        if (value is null) return null;
        if (value is T typed) return typed;
        throw new InvalidCastException($"Foreign value of type {value.GetType()} is not assignable to {typeof(T)}.");
    }

    /// <summary>Copies <paramref name="cells"/> to the heap at
    /// <paramref name="start"/>, every heap index in them moved by
    /// <paramref name="delta"/> (<see cref="TermImage.Relocate"/>). The caller has
    /// reserved the cells.</summary>
    public void CopyRelocated(ReadOnlySpan<Cell> cells, int start, int delta)
    {
        var heap = _heap;
        for (int i = 0; i < cells.Length; i++)
            heap[start + i] = TermImage.Relocate(cells[i], delta);
    }

    /// <summary>
    /// Allocates a float header cell and its paired INT cell contiguously on the heap
    /// and returns the heap index of the header. Together they encode the 64-bit double
    /// per the two-cell layout in <see cref="Cell.MakeFloat(double, int)"/>.
    /// </summary>
    public int MakeFloat(double value)
    {
        int headerIdx = AllocateHeap(2);
        var (header, paired) = Cell.MakeFloat(value, headerIdx + 1);
        _heap[headerIdx] = header;
        _heap[headerIdx + 1] = paired;
        return headerIdx;
    }

    /// <summary>
    /// Allocates a PSTR header, the necessary buffer cells (each holding three UTF-16
    /// code units), and a tail cell initialised to <c>[]</c>, contiguously on the heap.
    /// Returns the heap index of the header. Total cells used: <c>1 + ceil(len/3) + 1</c>.
    /// </summary>
    /// <summary>Like <see cref="MakePstr"/> but leaves the tail cell an unbound
    /// variable instead of <c>[]</c>, so the result is a partial list. Returns
    /// the header index; the tail's own index is
    /// <see cref="GetPstrTailIndex"/> of it.
    ///
    /// <para>This is what lazy stream reading is built on: a window of text
    /// whose tail is a frozen variable, so a DCG walking it pulls the next
    /// window only when it reaches the end of this one. The design always
    /// admitted the shape — a PSTR tail may be a <c>Ref</c> — and this is the
    /// constructor for it.</para></summary>
    public int MakePstrOpen(string value, TextKind kind)
    {
        int headerIdx = MakePstr(value, kind);
        int tailIdx = ComputePstrTailIndex(_heap[headerIdx]);
        _heap[tailIdx] = Cell.Ref(tailIdx);
        return headerIdx;
    }

    /// <summary>Builds the list of characters or codes named by
    /// <paramref name="kind"/>, packed (ADR-047 decision 8) — the single entry
    /// point every runtime text producer goes through. Returns a heap index
    /// whose cell is the list: the atom <c>[]</c> when the text is empty, a
    /// PSTR header otherwise.
    ///
    /// <para>This is where the arc's measurement lands: <c>atom_codes/2</c> of a
    /// 4000-character atom used to write 8002 cells and now writes 1337. Six
    /// near-identical cons builders across four files collapsed into it.</para></summary>
    public int MakeTextList(string text, TextKind kind)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length != 0) return MakePstr(text, kind);
        int nil = AllocateHeap(1);
        _heap[nil] = Cell.Atom(AtomTable.EmptyListId);
        return nil;
    }

    /// <summary>ADR-063: builds a ground term by copying its image at the heap
    /// top, and returns the cell that names it. The cells are new and above
    /// HB, so nothing is trailed.</summary>
    public Cell BuildImage(TermImage image)
    {
        int start = AllocateHeap(image.Length);
        image.CopyTo(_heap, start);
        if (image.HasHoles) FillHoles(image, start, 0, image.Length, marks: true);
        return image.RootCell(start);
    }

    // The holes in the range, in their order: a register's cell into the
    // image (a bare ATTVAR as a REF to its home, as unify_value writes one:
    // the attribute table keys on a cell's own address), the register at
    // the image's unbound cell, or the mark in the temporary of a part
    // whose block is in the range. The cells are the youngest on the heap,
    // so nothing is bound and nothing is trailed.
    private void FillHoles(TermImage image, int start, int from, int to, bool marks)
    {
        var holes = image.Holes;
        for (int i = 0; i < holes.Length; i++)
        {
            var h = holes[i];
            if (h.Offset < from || h.Offset >= to) continue;
            if (h.IsSentinel)
            {
                if (marks) SetRegister(h.Slot, CopiedMark);
                continue;
            }
            int idx = start + h.Offset;
            if (h.IsOut)
            {
                if (h.IsY) SetY(h.Slot, Cell.Ref(idx));
                else SetRegister(h.Slot, Cell.Ref(idx));
            }
            else
            {
                Cell v = h.IsY ? GetY(h.Slot) : GetRegister(h.Slot);
                _heap[idx] = v.Tag == Tag.AttVar ? Cell.Ref(v.AsHeapIndex) : v;
            }
        }
    }

    /// <summary>The cell a copied argument's deferred temporaries hold, for
    /// <c>skip_if_copied</c>: a raw integer, which the collector knows is no
    /// reference and which no matching stream leaves in a register.</summary>
    public static readonly Cell CopiedMark = Cell.RawInt(0x5C0D1E);

    public static bool IsCopiedMark(Cell c) => c.Data == CopiedMark.Data;

    /// <summary>ADR-063, heads: <c>get_blit</c>. The argument unbound, the
    /// image is built (holes filled, deferred temporaries marked) and the
    /// variable bound to it, as <c>get_structure</c> binds one in write mode,
    /// an attributed one with its wakeups queued: true, and the caller skips
    /// the matching stream. Bound, or no variable: false, and the stream
    /// matches as it always did.</summary>
    public bool GetBlit(TermImage image, int regIdx)
    {
        // A hole may hold the variable the copy binds: under the occurs
        // check the stream, which tests every cell it stores, matches.
        if (OccursMode != 0) return false;
        Cell c = _registers[regIdx];
        if (c.Tag is not (Tag.Ref or Tag.AttVar)) return false;
        int addr = Deref(c.AsHeapIndex);
        Cell v = _heap[addr];
        if (v.Tag == Tag.Ref)
        {
            if (v.AsHeapIndex != addr) return false;   // bound through the chain: the stream matches it
            Bind(addr, BuildImage(image));
            return true;
        }
        if (v.Tag == Tag.AttVar)
        {
            BindAttVarToCopy(addr, image, 0, Tag.Ref);
            return true;
        }
        return false;
    }

    // As GetStructureSlow: the value needs an address of its own for the
    // hooks, so the root cell goes on the heap before the copy; the whole
    // image when the block cell's tag is REF, else the block it names.
    private Cell BindAttVarToCopy(int addr, TermImage image, int offset, Tag block)
    {
        int h = AllocateHeap(1);
        Cell root = block == Tag.Ref ? BuildImage(image) : CopyBlock(image, offset, block);
        _heap[h] = root;
        QueueAttrWakeups(addr, h);
        BindAttVarToValue(addr, h, root);
        return root;
    }

    // The matcher's queue of the blocks still to take, pairs of an image
    // offset and a heap index of the cell that names one; a plain array,
    // grown by hand: the IL tier's helper analysis descends into this code,
    // and a generic collection's methods are not all its.
    private int[]? _matchQueue;

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void EnqueueMatchPair(ref int tail, int offset, int at)
    {
        var queue = _matchQueue!;
        if (tail + 2 > queue.Length)
        {
            var bigger = new int[queue.Length * 2];
            for (int i = 0; i < queue.Length; i++) bigger[i] = queue[i];
            _matchQueue = queue = bigger;
        }
        queue[tail++] = offset;
        queue[tail++] = at;
    }

    /// <summary>ADR-063, heads: <c>unify_blit</c>. The register holds the copy
    /// mark (its argument was copied whole, this part with it): true.
    /// Otherwise the register's term is unified with the image, a bound cell
    /// against the image's cell by cell and an unbound one bound to a copy
    /// of the image from that cell down; the holes read and write their
    /// registers as the part's stream would in read mode.</summary>
    public bool UnifyBlit(TermImage image, int regIdx)
    {
        Cell c = _registers[regIdx];
        return c.Data == CopiedMark.Data || MatchImage(image, c);
    }

    private bool MatchImage(TermImage image, Cell c)
    {
        int addr = -1;
        if (c.Tag is Tag.Ref or Tag.AttVar)
        {
            addr = Deref(c.AsHeapIndex);
            c = _heap[addr];
        }
        // A hole may hold the variable the match binds: under the occurs
        // check the general unification, which tests for that, takes a copy.
        if (OccursMode != 0) return UnifyCells(addr >= 0 ? Cell.Ref(addr) : c, BuildImage(image));
        if (c.Tag == Tag.Ref)
        {
            Bind(addr, BuildImage(image));
            return true;
        }
        if (c.Tag == Tag.AttVar)
        {
            BindAttVarToCopy(addr, image, 0, Tag.Ref);
            return true;
        }
        // Packed text is a list (ADR-047), and no image cell is: the image's
        // list meets it in the general unification, on a copy.
        if (c.Tag == Tag.Pstr && image.Root == Tag.Lis)
            return UnifyCells(addr >= 0 ? Cell.Ref(addr) : c, BuildImage(image));
        if (c.Tag != image.Root) return false;
        _matchQueue ??= new int[64];
        var cells = image.Cells;
        var arities = image.BlockArities;
        int head = 0, tail = 0;
        if (!MatchBlock(image, cells, arities, 0, image.Root == Tag.Lis, c.AsHeapIndex, ref tail, out int next, out int nextAt)) return false;
        while (true)
        {
            // The block the stream takes next: the last argument's, inline,
            // else the oldest in the queue.
            int offset, at;
            if (next >= 0) { offset = next; at = nextAt; next = -1; }
            else if (head < tail) { offset = _matchQueue[head++]; at = _matchQueue[head++]; }
            else break;
            Cell ic = cells[offset];
            int a = Deref(at);
            Cell v = _heap[a];
            if (v.Tag == Tag.Ref)
            {
                Bind(a, CopyBlock(image, ic.AsHeapIndex, ic.Tag));
                continue;
            }
            if (v.Tag == Tag.AttVar)
            {
                BindAttVarToCopy(a, image, ic.AsHeapIndex, ic.Tag);
                continue;
            }
            if (v.Tag == Tag.Pstr && ic.Tag == Tag.Lis)
            {
                if (!UnifyCells(Cell.Ref(a), CopyBlock(image, ic.AsHeapIndex, ic.Tag))) return false;
                continue;
            }
            if (v.Tag != ic.Tag) return false;
            if (!MatchBlock(image, cells, arities, ic.AsHeapIndex, ic.Tag == Tag.Lis, v.AsHeapIndex, ref tail, out next, out nextAt)) return false;
        }
        // The parts nested under the term are on the heap, matched or
        // copied: their streams skip on the mark, as after a copy.
        var holes = image.Holes;
        for (int i = 0; i < holes.Length; i++)
            if (holes[i].IsSentinel) SetRegister(holes[i].Slot, CopiedMark);
        return true;
    }

    /// <summary>Fact tables: the register unified with the term
    /// the cell at <paramref name="cellOffset"/> of a ground image names, a
    /// structure or a list: bound, matched against the image; unbound, bound
    /// to a copy of the block.</summary>
    public bool UnifyRegisterWithImageBlock(TermImage image, int cellOffset, int regIdx)
    {
        var cells = image.Cells;
        Cell ic = cells[cellOffset];
        Cell c = _registers[regIdx];
        int addr = -1;
        if (c.Tag is Tag.Ref or Tag.AttVar)
        {
            addr = Deref(c.AsHeapIndex);
            c = _heap[addr];
        }
        if (OccursMode != 0 || c.Tag == Tag.AttVar || (c.Tag == Tag.Pstr && ic.Tag == Tag.Lis))
            return UnifyCells(addr >= 0 ? Cell.Ref(addr) : c, CopyBlock(image, ic.AsHeapIndex, ic.Tag));
        if (c.Tag == Tag.Ref)
        {
            Bind(addr, CopyBlock(image, ic.AsHeapIndex, ic.Tag));
            return true;
        }
        if (c.Tag != ic.Tag) return false;
        _matchQueue ??= new int[64];
        var arities = image.BlockArities;
        int head = 0, tail = 0;
        if (!MatchBlock(image, cells, arities, ic.AsHeapIndex, ic.Tag == Tag.Lis, c.AsHeapIndex, ref tail, out int next, out int nextAt)) return false;
        while (true)
        {
            int offset, at;
            if (next >= 0) { offset = next; at = nextAt; next = -1; }
            else if (head < tail) { offset = _matchQueue[head++]; at = _matchQueue[head++]; }
            else break;
            Cell bc = cells[offset];
            int a = Deref(at);
            Cell v = _heap[a];
            if (v.Tag == Tag.Ref)
            {
                Bind(a, CopyBlock(image, bc.AsHeapIndex, bc.Tag));
                continue;
            }
            if (v.Tag == Tag.AttVar || (v.Tag == Tag.Pstr && bc.Tag == Tag.Lis))
            {
                if (!UnifyCells(Cell.Ref(a), CopyBlock(image, bc.AsHeapIndex, bc.Tag))) return false;
                continue;
            }
            if (v.Tag != bc.Tag) return false;
            if (!MatchBlock(image, cells, arities, bc.AsHeapIndex, bc.Tag == Tag.Lis, v.AsHeapIndex, ref tail, out next, out nextAt)) return false;
        }
        return true;
    }

    // Fact tables: the work of UnifyArgsWithOpenHead. Pairs of
    // an image cell and the call's cell still to unify, and what each
    // variable of the head stands for in this call, by its cell's offset.
    private Cell[]? _openPairs;
    private int[]? _openVarOffsets;
    private Cell[]? _openVarCells;
    private int _openVars;

    private void PushOpenPair(ref int top, Cell imageCell, Cell callCell)
    {
        var pairs = _openPairs!;
        if (top + 2 > pairs.Length)
        {
            var bigger = new Cell[pairs.Length * 2];
            for (int i = 0; i < top; i++) bigger[i] = pairs[i];
            _openPairs = pairs = bigger;
        }
        pairs[top++] = imageCell;
        pairs[top++] = callCell;
    }

    private bool TryOpenVar(int offset, out Cell cell)
    {
        var offsets = _openVarOffsets!;
        for (int i = 0; i < _openVars; i++)
            if (offsets[i] == offset) { cell = _openVarCells![i]; return true; }
        cell = default;
        return false;
    }

    private void SetOpenVar(int offset, Cell cell)
    {
        if (_openVars == _openVarOffsets!.Length)
        {
            Array.Resize(ref _openVarOffsets, _openVars * 2);
            Array.Resize(ref _openVarCells, _openVars * 2);
        }
        // An attributed variable is named by a REF to its home: a copy of
        // its cell would be a second variable.
        _openVarOffsets![_openVars] = offset;
        _openVarCells![_openVars++] = cell.Tag == Tag.AttVar ? Cell.Ref(cell.AsHeapIndex) : cell;
    }

    /// <summary>Fact tables: the argument registers unified with
    /// the head of a fact that has variables, from its image. A variable of
    /// the fact is one term for the whole call: what the call holds where
    /// it first meets it. Nothing of the head is copied but the blocks an
    /// unbound variable of the call is bound to.</summary>
    public bool UnifyArgsWithOpenHead(TermImage image, int arity)
    {
        var cells = image.Cells;
        if (OccursMode != 0)
        {
            int copy = BuildImage(image).AsHeapIndex;
            for (int i = 0; i < arity; i++)
                if (!UnifyRegisterWithHeapAt(i, copy + 1 + i)) return false;
            return true;
        }
        _openPairs ??= new Cell[32];
        _openVarOffsets ??= new int[8];
        _openVarCells ??= new Cell[8];
        _openVars = 0;
        var arities = image.BlockArities;
        int top = 0;
        for (int i = arity - 1; i >= 0; i--) PushOpenPair(ref top, cells[i + 1], _registers[i]);
        while (top > 0)
        {
            Cell c = _openPairs![--top];
            Cell ic = _openPairs[--top];
            switch (ic.Tag)
            {
                case Tag.Atom:
                case Tag.Int:
                {
                    Cell v = c;
                    int a = -1;
                    if (v.Tag is Tag.Ref or Tag.AttVar) { a = Deref(v.AsHeapIndex); v = _heap[a]; }
                    if (v.Tag == Tag.Ref) { Bind(a, ic); break; }
                    if (v.Data == ic.Data) break;
                    if (v.Tag is Tag.Atom or Tag.Int) return false;
                    if (!UnifyCells(ic, a >= 0 ? Cell.Ref(a) : v)) return false;
                    break;
                }
                case Tag.Str:
                case Tag.Lis:
                {
                    Cell v = c;
                    int a = -1;
                    if (v.Tag is Tag.Ref or Tag.AttVar) { a = Deref(v.AsHeapIndex); v = _heap[a]; }
                    if (v.Tag == Tag.Ref)
                    {
                        Bind(a, CopyOpenBlock(image, cells, arities, ic));
                        break;
                    }
                    if (v.Tag == Tag.AttVar || (v.Tag == Tag.Pstr && ic.Tag == Tag.Lis))
                    {
                        if (!UnifyCells(a >= 0 ? Cell.Ref(a) : v, CopyOpenBlock(image, cells, arities, ic))) return false;
                        break;
                    }
                    if (v.Tag != ic.Tag) return false;
                    int p = ic.AsHeapIndex, at = v.AsHeapIndex;
                    if (ic.Tag == Tag.Lis)
                    {
                        PushOpenPair(ref top, cells[p + 1], _heap[at + 1]);
                        PushOpenPair(ref top, cells[p], _heap[at]);
                        break;
                    }
                    if (cells[p].Data != _heap[at].Data) return false;
                    int n = arities[p];
                    for (int j = n - 1; j >= 0; j--) PushOpenPair(ref top, cells[p + 1 + j], _heap[at + 1 + j]);
                    break;
                }
                case Tag.Ref:
                {
                    int p = ic.AsHeapIndex;
                    Cell t = cells[p];
                    if (t.Tag is Tag.Float or Tag.Pstr)
                    {
                        // A boxed literal: a copy, unified as the cells are.
                        int end = t.Tag == Tag.Float ? p + 2 : TermImage.PstrBlockEnd(p, t);
                        int h = AllocateHeap(end - p);
                        image.CopyBlockTo(_heap, h, p, end);
                        if (!UnifyCells(c, Cell.Ref(h))) return false;
                        break;
                    }
                    if (TryOpenVar(p, out Cell bound))
                    {
                        if (!UnifyCells(bound, c)) return false;
                    }
                    else SetOpenVar(p, c);
                    break;
                }
                default:
                    return false;
            }
        }
        return true;
    }

    // A copy of the block an image cell names, at the heap top, each of its
    // variables the term the call already gave it, or a new variable the
    // rest of the call shares.
    private Cell CopyOpenBlock(TermImage image, ReadOnlySpan<Cell> cells, ReadOnlySpan<int> arities, Cell ic)
    {
        int offset = ic.AsHeapIndex;
        int end = image.BlockEnd(offset);
        int h = AllocateHeap(end - offset);
        image.CopyBlockTo(_heap, h, offset, end);
        int delta = h - offset;
        // The block's argument cells, by its structure: a float's bits and a
        // string's units are no cells to look at.
        int top = 0;
        var walk = _matchQueue ??= new int[64];
        void Visit(int at)
        {
            if (top == walk.Length)
            {
                var bigger = new int[walk.Length * 2];
                for (int i = 0; i < top; i++) bigger[i] = walk[i];
                _matchQueue = walk = bigger;
            }
            walk[top++] = at;
        }
        if (ic.Tag == Tag.Lis) { Visit(offset); Visit(offset + 1); }
        else for (int j = 0, n = arities[offset]; j < n; j++) Visit(offset + 1 + j);
        while (top > 0)
        {
            int at = walk[--top];
            Cell x = cells[at];
            switch (x.Tag)
            {
                case Tag.Str:
                {
                    int q = x.AsHeapIndex;
                    for (int j = 0, n = arities[q]; j < n; j++) Visit(q + 1 + j);
                    break;
                }
                case Tag.Lis:
                    Visit(x.AsHeapIndex);
                    Visit(x.AsHeapIndex + 1);
                    break;
                case Tag.Ref:
                {
                    int q = x.AsHeapIndex;
                    if (cells[q].Tag is Tag.Float or Tag.Pstr) break;
                    if (TryOpenVar(q, out Cell bound)) _heap[at + delta] = bound;
                    else if (q >= offset && q < end)
                    {
                        // Its own cell is in the block: the copy of it is
                        // the variable.
                        _heap[q + delta] = Cell.Ref(q + delta);
                        if (at != q) _heap[at + delta] = Cell.Ref(q + delta);
                        SetOpenVar(q, Cell.Ref(q + delta));
                    }
                    else
                    {
                        _heap[at + delta] = Cell.Ref(at + delta);
                        SetOpenVar(q, Cell.Ref(at + delta));
                    }
                    break;
                }
            }
        }
        return ic.Tag == Tag.Lis ? Cell.Lis(h) : Cell.Str(h);
    }

    // A block's own cells in order; its nested blocks are left for the loop
    // in the order the streams run them (ADR-063): the last argument's
    // inline when the stream builds it so, the others first in first out.
    // So a variable's Out hole is met before its In holes, as the stream
    // meets its first cell before the others.
    private bool MatchBlock(TermImage image, ReadOnlySpan<Cell> cells, ReadOnlySpan<int> arities,
        int offset, bool list, int at, ref int tail, out int next, out int nextAt)
    {
        next = -1;
        nextAt = -1;
        int first = offset, n = 2;
        if (!list)
        {
            if (cells[offset].Data != _heap[at].Data) return false;   // the functor
            first = offset + 1;
            at++;
            n = arities[offset];
        }
        for (int i = 0; i < n; i++)
        {
            Cell ic = cells[first + i];
            switch (ic.Tag)
            {
                case Tag.Atom:
                case Tag.Int:
                {
                    // As UnifyHeapWithCell's fast path: an unbound cell takes
                    // the constant, a constant compares, the rest unify.
                    int a = Deref(at + i);
                    Cell hv = _heap[a];
                    if (hv.Tag == Tag.Ref) { Bind(a, ic); break; }
                    if (hv.Data == ic.Data) break;
                    if (hv.Tag is Tag.Atom or Tag.Int) return false;
                    if (!UnifyCells(ic, Cell.Ref(a))) return false;
                    break;
                }
                case Tag.Str:
                case Tag.Lis:
                    if (i == n - 1 && !image.BlockHasBoxedArgument(ic.AsHeapIndex))
                    {
                        next = first + i;
                        nextAt = at + i;
                    }
                    else
                    {
                        EnqueueMatchPair(ref tail, first + i, at + i);
                    }
                    break;
                case Tag.Ref:
                {
                    int p = ic.AsHeapIndex;
                    Cell t = cells[p];
                    if (t.Tag is Tag.Float or Tag.Pstr)
                    {
                        // A boxed literal: a copy, unified as the cells are.
                        int end = t.Tag == Tag.Float ? p + 2 : TermImage.PstrBlockEnd(p, t);
                        int h = AllocateHeap(end - p);
                        image.CopyBlockTo(_heap, h, p, end);
                        if (!UnifyCells(Cell.Ref(at + i), Cell.Ref(h))) return false;
                        break;
                    }
                    if (!MatchVariable(image, p, at + i)) return false;
                    break;
                }
                default:
                    throw new InvalidOperationException($"An image argument cell of tag {ic.Tag}.");
            }
        }
        return true;
    }

    // A named variable's cell is a hole naming its register: an Out hole,
    // the cell the stream meets first, takes the heap cell into the register
    // (as unify_variable does in read mode); an In hole unifies the
    // register, set by then, with the heap cell. A cell with no hole is an
    // anonymous variable.
    private bool MatchVariable(TermImage image, int p, int at)
    {
        var holes = image.Holes;
        for (int i = 0; i < holes.Length; i++)
        {
            var h = holes[i];
            if (h.Offset != p || h.IsSentinel) continue;
            if (h.IsOut)
            {
                Cell src = _heap[at];
                Cell v = src.Tag == Tag.AttVar ? Cell.Ref(at) : src;
                if (h.IsY) SetY(h.Slot, v); else SetRegister(h.Slot, v);
                return true;
            }
            return h.IsY ? UnifyPermanentWithHeapAt(h.Slot, at) : UnifyRegisterWithHeapAt(h.Slot, at);
        }
        return true;
    }

    // A copy of the sub-term whose block starts at the offset, at the heap
    // top, its holes applied and the parts under it marked; the cell that
    // names it.
    private Cell CopyBlock(TermImage image, int offset, Tag block)
    {
        int end = image.BlockEnd(offset);
        int h = AllocateHeap(end - offset);
        image.CopyBlockTo(_heap, h, offset, end);
        if (image.HasHoles) FillHoles(image, h - offset, offset, end, marks: true);
        return block == Tag.Lis ? Cell.Lis(h) : Cell.Str(h);
    }

    /// <summary>ADR-063, the read-only stream: <paramref name="cell"/>, a
    /// cell of the term, dereferenced, as a structure of
    /// <paramref name="functorId"/>: the index past its functor cell.
    /// Unbound, the variable is bound to a copy of the image's block at
    /// <paramref name="offset"/>, an attributed one with its wakeups queued,
    /// and the index is the copy's: the stream reads the copy as it reads
    /// any term. Anything else is -1.</summary>
    public int ReadNested(long cell, int functorId, TermImage image, int offset)
    {
        var c = new Cell(cell);
        if (c.Tag == Tag.Str) return _heap[c.AsHeapIndex].AsFunctorId == functorId ? c.AsHeapIndex + 1 : -1;
        if (c.Tag is not (Tag.Ref or Tag.AttVar)) return -1;
        int a = Deref(c.AsHeapIndex);
        Cell v = _heap[a];
        if (v.Tag == Tag.Str)
        {
            int f = v.AsHeapIndex;
            return _heap[f].AsFunctorId == functorId ? f + 1 : -1;
        }
        return ReadNestedSlow(a, v, image, offset, Tag.Str);
    }

    /// <summary>As <see cref="ReadNested"/> for a list: the index of its pair.</summary>
    public int ReadNestedList(long cell, TermImage image, int offset)
    {
        var c = new Cell(cell);
        if (c.Tag == Tag.Lis) return c.AsHeapIndex;
        if (c.Tag is not (Tag.Ref or Tag.AttVar)) return -1;
        int a = Deref(c.AsHeapIndex);
        Cell v = _heap[a];
        if (v.Tag == Tag.Lis) return v.AsHeapIndex;
        return ReadNestedSlow(a, v, image, offset, Tag.Lis);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private int ReadNestedSlow(int a, Cell v, TermImage image, int offset, Tag block)
    {
        Cell copy;
        if (v.Tag == Tag.Ref)
        {
            copy = CopyBlock(image, offset, block);
            // A hole may hold the variable itself: under the occurs check
            // the general unification, which tests for that, takes the copy.
            if (OccursMode == 0) Bind(a, copy);
            else if (!UnifyCells(Cell.Ref(a), copy)) return -1;
        }
        else if (v.Tag == Tag.AttVar)
        {
            copy = BindAttVarToCopy(a, image, offset, block);
        }
        else
        {
            return -1;
        }
        return block == Tag.Lis ? copy.AsHeapIndex : copy.AsHeapIndex + 1;
    }

    /// <summary>ADR-063, the read-only stream: <c>unify_variable_y</c> in
    /// read mode, the heap cell at <paramref name="at"/> into the frame
    /// slot, a bare attributed variable as a REF to its home.</summary>
    public void UnifyVariableYAt(int slot, int at)
    {
        Cell src = _heap[at];
        SetY(slot, src.Tag == Tag.AttVar ? Cell.Ref(at) : src);
    }

    public int MakePstr(string value, TextKind kind)
    {
        ArgumentNullException.ThrowIfNull(value);
        int codeUnits = value.Length;
        // Text longer than a PSTR header can measure. The length is the
        // ENCODING's limit, so this is a capacity refusal a program can
        // catch -- and it must be raised here, where the text arrives, not
        // discovered inside Cell.Pstr, whose range check guards a cell
        // layout and reaches a user as a .NET exception nothing can handle
        // (issue #112: capturing the output of a looping goal).
        if (codeUnits > Cell.MaxPstrLength)
            throw new PrologRuntimeException("resource_error", "text_length") { Origin = ErrorOrigin.Engine };
        int bufferCellCount = (codeUnits + Cell.PstrCodeUnitsPerBuffer - 1) / Cell.PstrCodeUnitsPerBuffer;
        int totalCells = 1 + bufferCellCount + 1;

        int headerIdx = AllocateHeap(totalCells);
        int bufferStart = headerIdx + 1;
        int tailIdx = bufferStart + bufferCellCount;

        bool astral = false;
        for (int i = 0; i < bufferCellCount; i++)
        {
            int basePos = i * Cell.PstrCodeUnitsPerBuffer;
            int cu0 = basePos < codeUnits ? value[basePos] : 0;
            int cu1 = (basePos + 1) < codeUnits ? value[basePos + 1] : 0;
            int cu2 = (basePos + 2) < codeUnits ? value[basePos + 2] : 0;
            astral |= (cu0 & 0xF800) == 0xD800 || (cu1 & 0xF800) == 0xD800
                || (cu2 & 0xF800) == 0xD800;
            _heap[bufferStart + i] = Cell.PstrBuffer(cu0, cu1, cu2);
        }

        _heap[tailIdx] = Cell.Atom(AtomTable.EmptyListId);
        _heap[headerIdx] = Cell.Pstr(codeUnits, bufferStart, 0, kind, astral);
        return headerIdx;
    }

    /// <summary>
    /// Reconstructs the .NET string represented by the PSTR header at <paramref name="headerIdx"/>.
    /// Reads each segment's code units then follows the tail cell — the lazy concat
    /// chains multiple PSTR pieces together by storing a <see cref="Tag.Pstr"/> cell in the
    /// tail position, and this walker treats such tails as continuation segments.
    /// </summary>
    public string AsPstrString(int headerIdx)
    {
        Cell header = _heap[headerIdx];
        if (header.Tag != Tag.Pstr)
            throw new InvalidOperationException($"Cell tag is {header.Tag}, expected Pstr.");
        var sb = new System.Text.StringBuilder(header.AsPstrLength);
        AppendPstrChain(sb, header);
        return sb.ToString();
    }

    /// <summary>Reads a PSTR chain's text starting
    /// at the given (already dereferenced) <see cref="Tag.Pstr"/> cell
    /// and returns the final non-PSTR tail cell (dereferenced), so
    /// list-walking builtins (<c>atom_codes/2</c>, <c>number_codes/2</c>,
    /// …) can consume a partial string as the code list it represents —
    /// including a PSTR sitting in the tail of an ordinary cons chain,
    /// e.g. <c>[0'a | "bc"]</c>.</summary>
    public string ReadPstrChain(Cell header, out Cell tail)
    {
        var sb = new System.Text.StringBuilder(header.AsPstrLength);
        TextKind kind = header.AsPstrKind;
        while (header.Tag == Tag.Pstr && header.AsPstrKind == kind)
        {
            int length = header.AsPstrLength;
            for (int i = 0; i < length; i++)
                sb.Append((char)GetPstrCodeUnit(header, i));
            Cell t = _heap[ComputePstrTailIndex(header)];
            if (t.Tag == Tag.Ref)
                t = _heap[Deref(t.AsHeapIndex)];
            header = t;
        }
        tail = header;
        return sb.ToString();
    }

    private void AppendPstrChain(System.Text.StringBuilder sb, Cell header)
    {
        TextKind kind = header.AsPstrKind;
        while (header.Tag == Tag.Pstr && header.AsPstrKind == kind)
        {
            int length = header.AsPstrLength;
            for (int i = 0; i < length; i++)
                sb.Append((char)GetPstrCodeUnit(header, i));
            int tailIdx = ComputePstrTailIndex(header);
            Cell tail = _heap[tailIdx];
            if (tail.Tag == Tag.Ref)
            {
                int derefIdx = Deref(tail.AsHeapIndex);
                tail = _heap[derefIdx];
            }
            header = tail;
        }
    }

    /// <summary>Total logical length of a PSTR chain in UTF-16 code units —
    /// follows tail cells when they are <see cref="Tag.Pstr"/> (the
    /// lazy concat representation). Returns the immediate segment's length
    /// when the tail is anything else.</summary>
    public int GetPstrChainLength(int headerIdx)
    {
        int total = 0;
        Cell header = _heap[headerIdx];
        TextKind kind = header.AsPstrKind;
        while (header.Tag == Tag.Pstr && header.AsPstrKind == kind)
        {
            total += header.AsPstrLength;
            int tailIdx = ComputePstrTailIndex(header);
            Cell tail = _heap[tailIdx];
            if (tail.Tag == Tag.Ref)
            {
                int derefIdx = Deref(tail.AsHeapIndex);
                tail = _heap[derefIdx];
            }
            header = tail;
        }
        return total;
    }

    /// <summary>Lazy <c>pstr_concat</c>: builds a new PSTR whose
    /// buffer holds <paramref name="aIdx"/>'s logical content (flattening
    /// any pre-existing tail chain) and whose tail cell stores a
    /// <see cref="Tag.Pstr"/> reference to <paramref name="bIdx"/>'s
    /// header. The result's right side (B) is shared without copying;
    /// only the left side is materialised into a fresh buffer. For
    /// concat-then-decompose grammar pipelines this avoids the
    /// <c>O(N_b)</c> cell allocation per join that the eager
    /// <c>MakePstr(aStr + bStr)</c> path used to pay.
    ///
    /// <para>Special cases: when A or B is logically empty, the result
    /// is just the non-empty side (no allocation). When B is empty but
    /// non-PSTR (e.g. the <c>[]</c> atom — caller's responsibility to
    /// recognise that case), the caller should fall back to the eager
    /// path.</para></summary>
    public int MakePstrConcat(int aIdx, int bIdx)
    {
        Cell aHdr = _heap[aIdx];
        Cell bHdr = _heap[bIdx];
        if (aHdr.Tag != Tag.Pstr)
            throw new InvalidOperationException(
                $"MakePstrConcat: A's cell tag is {aHdr.Tag}, expected Pstr.");
        if (bHdr.Tag != Tag.Pstr)
            throw new InvalidOperationException(
                $"MakePstrConcat: B's cell tag is {bHdr.Tag}, expected Pstr.");
        // Chaining a chars segment onto a codes one would build the mixed list
        // [a,b,c,97,98] behind a single header, and every chain walker would
        // have to stop mid-buffer. Callers concatenate same-kind text or fall
        // back to the cons path.
        if (aHdr.AsPstrKind != bHdr.AsPstrKind)
            throw new InvalidOperationException(
                $"MakePstrConcat: A is {aHdr.AsPstrKind}, B is {bHdr.AsPstrKind}.");

        int totalALength = GetPstrChainLength(aIdx);
        int bChainLength = GetPstrChainLength(bIdx);
        if (totalALength == 0) return bIdx;
        if (bChainLength == 0) return aIdx;

        int bufferCellCount =
            (totalALength + Cell.PstrCodeUnitsPerBuffer - 1) / Cell.PstrCodeUnitsPerBuffer;
        int totalCells = 1 + bufferCellCount + 1;
        int headerIdx = AllocateHeap(totalCells);
        int bufferStart = headerIdx + 1;
        int tailIdx = bufferStart + bufferCellCount;

        // Copy A's full content (following any existing chain) into the
        // new buffer in 3-code-unit groups.
        var aChars = new char[totalALength];
        FillCharsFromPstrChain(_heap[aIdx], aChars);
        for (int i = 0; i < bufferCellCount; i++)
        {
            int basePos = i * Cell.PstrCodeUnitsPerBuffer;
            int cu0 = basePos < totalALength ? aChars[basePos] : 0;
            int cu1 = (basePos + 1) < totalALength ? aChars[basePos + 1] : 0;
            int cu2 = (basePos + 2) < totalALength ? aChars[basePos + 2] : 0;
            _heap[bufferStart + i] = Cell.PstrBuffer(cu0, cu1, cu2);
        }

        // Tail of the new PSTR is B's header value — by storing a Pstr
        // cell here we extend the chain without copying B's buffer. The
        // unification path's recursive Unify on tail indices follows the
        // chain transparently (UnifyPstrPstr dispatches on Pstr-Pstr).
        _heap[tailIdx] = _heap[bIdx];
        bool aAstral = false;
        for (int i = 0; i < totalALength && !aAstral; i++)
            aAstral = (aChars[i] & 0xF800) == 0xD800;
        _heap[headerIdx] = Cell.Pstr(totalALength, bufferStart, 0, aHdr.AsPstrKind, aAstral);
        return headerIdx;
    }

    private void FillCharsFromPstrChain(Cell header, char[] dst)
    {
        int writeIdx = 0;
        TextKind kind = header.AsPstrKind;
        while (header.Tag == Tag.Pstr && header.AsPstrKind == kind)
        {
            int length = header.AsPstrLength;
            for (int i = 0; i < length; i++)
                dst[writeIdx++] = (char)GetPstrCodeUnit(header, i);
            int tailIdx = ComputePstrTailIndex(header);
            Cell tail = _heap[tailIdx];
            if (tail.Tag == Tag.Ref)
            {
                int derefIdx = Deref(tail.AsHeapIndex);
                tail = _heap[derefIdx];
            }
            header = tail;
        }
    }

    /// <summary>Heap index of the cell that immediately follows a PSTR's buffer cells.
    /// That cell is the tail value (typically <c>[]</c>, a variable, another PSTR, or
    /// a LIS in the "fallback to cons" case).</summary>
    /// <summary>Tail-cell index of a PSTR given the header cell rather than its
    /// heap address — a slice arrives as a computed value with no address of
    /// its own.</summary>
    public int GetPstrTailIndexOf(Cell header) => ComputePstrTailIndex(header);

    public int GetPstrTailIndex(int headerIdx)
    {
        Cell header = _heap[headerIdx];
        if (header.Tag != Tag.Pstr)
            throw new InvalidOperationException($"Cell tag is {header.Tag}, expected Pstr.");
        return ComputePstrTailIndex(header);
    }

    /// <summary>
    /// Reads the <paramref name="i"/>-th code unit (0-indexed within the PSTR's logical
    /// content) from the PSTR header at <paramref name="headerIdx"/>. Public surface for
    /// the interpreter's PSTR-aware opcodes.
    /// </summary>
    public int GetPstrCodeUnitAt(int headerIdx, int i)
    {
        Cell header = _heap[headerIdx];
        if (header.Tag != Tag.Pstr)
            throw new InvalidOperationException($"Cell tag is {header.Tag}, expected Pstr.");
        return GetPstrCodeUnit(header, i);
    }

    /// <summary>The element a packed list yields at a given position: a
    /// one-character atom or a code, per the header's <see cref="TextKind"/>.
    /// Every uncons path goes through here — the four of them producing their
    /// own head cell is how <c>X = "abc", X = [97,98,99]</c> came to fail
    /// through one cursor and succeed through another.</summary>
    private static Cell PstrHeadCell(TextKind kind, int codePoint)
    {
        if (kind == TextKind.Codes) return Cell.Int(codePoint);
        int cached = AtomTable.GetSingleCharAtomId(codePoint);
        return Cell.Atom(cached >= 0
            ? cached
            : AtomTable.Intern(Utf16Text.FromCodePoint(codePoint), permanent: false).Id);
    }

    /// <summary>The first character of a non-empty packed list: its code
    /// point and how many units it spans (2 for a surrogate pair, else 1).
    /// BMP-flagged headers never reach the pair check. A lone surrogate
    /// yields its own unit value — malformed text reads unit-wise, the same
    /// policy as everywhere else.</summary>
    internal int PstrHeadCodePoint(Cell header, out int unitsSpanned)
    {
        int u0 = GetPstrCodeUnit(header, 0);
        if (header.AsPstrIsAstral && header.AsPstrLength > 1
            && char.IsHighSurrogate((char)u0))
        {
            int u1 = GetPstrCodeUnit(header, 1);
            if (char.IsLowSurrogate((char)u1))
            {
                unitsSpanned = 2;
                return char.ConvertToUtf32((char)u0, (char)u1);
            }
        }
        unitsSpanned = 1;
        return u0;
    }

    /// <summary>The first element of a non-empty packed list as a cell value
    /// — no heap allocation, so clause-selection dispatch can key on it. A
    /// chars head may intern a one-character atom on a cache miss (managed
    /// allocation only, deterministic).</summary>
    public Cell PstrHeadElementCell(Cell header)
        => PstrHeadCell(header.AsPstrKind, PstrHeadCodePoint(header, out _));

    /// <summary>The tail of a non-empty packed list as a cell value: the
    /// stored tail (deref'd) when one element remains, else a virtual slice
    /// header. Never writes the heap — dispatch-safe.</summary>
    public Cell PstrTailCellValue(Cell header)
    {
        PstrHeadCodePoint(header, out int span);
        if (header.AsPstrLength == span)
        {
            int t = Deref(ComputePstrTailIndex(header));
            Cell tail = _heap[t];
            return tail.Tag is Tag.Ref or Tag.AttVar ? Cell.Ref(t) : tail;
        }
        int absoluteStart = header.AsPstrOffset + span;
        return Cell.Pstr(
            header.AsPstrLength - span,
            header.AsPstrBufferIndex + absoluteStart / Cell.PstrCodeUnitsPerBuffer,
            absoluteStart % Cell.PstrCodeUnitsPerBuffer,
            header.AsPstrKind, header.AsPstrIsAstral);
    }

    private int GetPstrCodeUnit(Cell header, int i)
    {
        int absolute = header.AsPstrOffset + i;
        int cellIdx = header.AsPstrBufferIndex + absolute / Cell.PstrCodeUnitsPerBuffer;
        int posInCell = absolute % Cell.PstrCodeUnitsPerBuffer;
        return _heap[cellIdx].AsPstrCodeUnit(posInCell);
    }

    private static int ComputePstrTailIndex(Cell header)
    {
        int length = header.AsPstrLength;
        int offset = header.AsPstrOffset;
        int bufferIdx = header.AsPstrBufferIndex;
        int bufferCellCount = (offset + length + Cell.PstrCodeUnitsPerBuffer - 1) / Cell.PstrCodeUnitsPerBuffer;
        return bufferIdx + bufferCellCount;
    }

    internal int ForeignTableCount => _foreignTable.Count;

    // ----- Trail accessors -----

    public int BindingTrailTop => _bindingTrailTop;
    public int BindingTrailCapacity => _bindingTrail.Length;
    public int ExtraTrailTop => _extraTrailTop;
    public int ExtraTrailCapacity => _extraTrail.Length;

    // ----- Activation register accessors (read-only for now; set by the interpreter later) -----

    public int E => _e;
    public int B => _b;
    public int B0 => _b0;
    public int P => _p;
    public int Cp => _cp;

    /// <summary>True after a get_structure/get_list against an unbound argument, or
    /// after a put_structure/put_list — the interpreter is building a fresh compound
    /// and subsequent <c>unify_*</c> opcodes write cells. False when an existing
    /// compound on the heap is being matched against.</summary>
    public bool WriteMode => _writeMode;

    /// <summary>Heap index of the next cell <c>unify_*</c> will read (in read mode)
    /// or write (in write mode). Advances by one per <c>unify_*</c> instruction
    /// (or by <c>count</c> for <c>unify_void count</c>).</summary>
    public int UnifyPointer => _unifyPointer;

    // ----- Deref -----

    /// <summary>
    /// Walks REF cells starting at <paramref name="heapIdx"/> until reaching a non-REF cell
    /// or a self-pointing REF (unbound variable). Returns the final heap index. Reading
    /// <see cref="GetHeap"/> at the returned index yields the dereferenced cell.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public int Deref(int heapIdx)
    {
        while (true)
        {
            Cell c = _heap[heapIdx];
            if (c.Tag != Tag.Ref) return heapIdx;
            int target = c.AsHeapIndex;
            if (target == heapIdx) return heapIdx; // unbound: self-pointer
            heapIdx = target;
        }
    }

    // ----- Bind / Trail -----

    /// <summary>
    /// Writes <paramref name="value"/> into the cell at <paramref name="varAddr"/>, trailing
    /// the previous value if the cell pre-dates the most recent choice point
    /// (<c>varAddr &lt; HB</c>). Caller is responsible for ensuring this is a valid binding
    /// (typically the cell is an unbound REF).
    /// </summary>
    public void Bind(int varAddr, Cell value)
    {
        _heap[varAddr] = value;
        if (varAddr < _hb)
            TrailBinding(varAddr);
    }

    /// <summary>Records the binding of <paramref name="varAddr"/> on the
    /// binding trail: the half of <see cref="Bind"/> generated code calls
    /// when the variable is older than HB (ADR-060).</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public void TrailBind(int varAddr) => TrailBinding(varAddr);

    // AggressiveInlining: with the capacity compare now inline
    // in EnsureBindingTrailCapacity this whole method flattens into the
    // Bind call sites as compare + store + increment.
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void TrailBinding(int heapIdx)
    {
        EnsureBindingTrailCapacity(1);
        _bindingTrail[_bindingTrailTop++] = heapIdx;
    }

    // ============================================================================
    // Attributed variables
    // ============================================================================

    /// <summary>True iff the deref'd cell at <paramref name="heapAddr"/>
    /// is an attributed variable.</summary>
    public bool IsAttVar(int heapAddr) => _heap[Deref(heapAddr)].Tag == Tag.AttVar;

    /// <summary>Number of attribute records allocated — diagnostic surface.</summary>
    internal int AttrTableCount => AttrRecordTotal;

    /// <summary>Attribute records currently held — a diagnostic.</summary>
    public int AttrRecordCount => AttrRecordTotal;

    /// <summary>A snapshot of the attribute table's keys — the heap home of
    /// every variable that carries attributes, or carried them before it was
    /// bound.
    ///
    /// <para>Entries outlive the binding because backtracking restores the
    /// ATTVAR cell (<see cref="BindAttVarToValue"/> trails the original):
    /// dropping one at bind time would bring the variable back with its
    /// constraints gone. That is the reason, and the only one — in particular
    /// it is not for <c>call_residue_vars/2</c>, whose second half filters
    /// bound variables out itself.</para>
    ///
    /// <para>Callers diff two snapshots by raw heap address, which is sound
    /// only while addresses do not move — today because the heap collector
    /// stands down whenever the attribute table is non-empty. A collector that
    /// runs with attributed variables live has to relocate the saved snapshots
    /// as well.</para></summary>
    public int[] AttrTableKeysSnapshot() => AttrHomes();

    /// <summary>True when the heap cell at <paramref name="addr"/> is an
    /// (unbound) attributed variable.</summary>
    public bool IsAttVarAt(int addr)
        // The attribute table keeps rows for variables backtracking freed
        // (ADR-052), and the heap array keeps their stale cells: an address
        // at or above the top is dead whatever its cell still reads.
        => (uint)addr < (uint)_heapTop && GetHeap(addr).Tag == Tag.AttVar;

    /// <summary>Attaches (or replaces) the attribute for
    /// <paramref name="moduleId"/> on the variable at
    /// <paramref name="varAddr"/>, whose value lives at
    /// <paramref name="valueHeapIdx"/>. A plain unbound variable is
    /// promoted to an attributed variable; an existing attributed
    /// variable's record is updated. Every mutation is trailed so it
    /// reverts on backtracking. Throws when the target isn't a
    /// variable.</summary>
    public void PutAttr(int varAddr, int moduleId, int valueHeapIdx)
    {
        int addr = Deref(varAddr);
        Cell cell = _heap[addr];
        if (cell.Tag == Tag.Ref && cell.AsHeapIndex == addr)
        {
            // Plain unbound variable → promote to an attributed
            // variable. The cell change is trailed as a ValueChange so
            // backtracking restores the plain REF. A fresh record is
            // installed under the home index, overwriting any orphan
            // left by a backtracked-then-reused heap slot.
            if (addr < _hb) TrailValueChange(addr, cell);
            _heap[addr] = Cell.AttVar(addr);
            AttrCreateRecord(addr);
        }
        else if (cell.Tag != Tag.AttVar)
        {
            // ISO shape: the embedding layer renders Detail as the
            // expected-type atom, so error(type_error(var, _), _).
            throw new PrologRuntimeException("type_error", "var") { Origin = ErrorOrigin.Engine };
        }

        int oldValue = AttrValueAt(addr, moduleId);
        TrailAttrChange(addr, moduleId, oldValue);
        AttrSet(addr, moduleId, valueHeapIdx);
    }

    /// <summary>Reads the attribute for <paramref name="moduleId"/> on
    /// the variable at <paramref name="varAddr"/>. Returns the heap
    /// index of the stored attribute value, or <c>-1</c> when the
    /// variable carries no such attribute (or isn't an attributed
    /// variable at all).</summary>
    public int GetAttr(int varAddr, int moduleId)
    {
        int addr = Deref(varAddr);
        if (_heap[addr].Tag != Tag.AttVar) return -1;
        // The record can be missing where the cell still reads AttVar (the
        // unwind's AttrModify case documents the same tolerance): treat it
        // as "no attribute" rather than throwing out of the engine. In
        // Debug it still asserts — a missing record outside those windows
        // is an invariant break worth catching.
        if (!AttrHasRecord(addr))
        {
            System.Diagnostics.Debug.Assert(false,
                $"AttVar at heap[{addr}] has no attr record");
            return -1;
        }
        return AttrValueAt(addr, moduleId);
    }

    /// <summary>Removes the attribute for <paramref name="moduleId"/>
    /// from the variable at <paramref name="varAddr"/>. A no-op (still
    /// succeeds) when the variable isn't attributed or carries no such
    /// attribute. The removal is trailed.</summary>
    public void DelAttr(int varAddr, int moduleId)
    {
        int addr = Deref(varAddr);
        if (_heap[addr].Tag != Tag.AttVar) return;
        int oldValue = AttrValueAt(addr, moduleId);
        if (oldValue < 0) return;
        TrailAttrChange(addr, moduleId, oldValue);
        if (AttrRemove(addr, moduleId) == 0)
        {
            // Last attribute gone → demote back to a plain unbound variable
            // (SWI semantics: attvar/1 is false again). Trailed like PutAttr's
            // promotion, so backtracking restores the AttVar cell — and with
            // it the record the trailed AttrChange entries repopulate.
            if (addr < _hb) TrailValueChange(addr, _heap[addr]);
            else AttrDropRecord(addr);
            _heap[addr] = Cell.UnboundVar(addr);
        }
    }

    /// <summary>The module ids that carry an attribute on the variable
    /// at <paramref name="varAddr"/> — empty when it isn't attributed.
    /// Used by the attvar-unification merge and by <c>copy_term/3</c>'s
    /// residual-goal projection.</summary>
    public IReadOnlyCollection<int> AttrModules(int varAddr)
    {
        int addr = Deref(varAddr);
        return _heap[addr].Tag == Tag.AttVar
            ? AttrModulesAt(addr)
            : Array.Empty<int>();
    }

    /// <summary>Diagnostic: the first heap address holding an AttVar cell
    /// with no attr-table record, or -1. An attributed variable exists only
    /// at its home with its record; anything else is a corruption tripwire's
    /// find.</summary>
    public int FindOrphanAttVar()
    {
        for (int i = 0; i < _heapTop; i++)
            if (_heap[i].Tag == Tag.AttVar && !AttrHasRecord(i))
                return i;
        return -1;
    }

    /// <summary>Diagnostic: a window of raw cells around an address, plus
    /// which of them have attr-table records.</summary>
    public string DumpHeapWindow(int at, int radius)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = System.Math.Max(0, at - radius);
             i <= System.Math.Min(_heapTop - 1, at + radius); i++)
            sb.Append($"[{i}]={_heap[i].Tag}:{_heap[i].Data & Cell.PayloadMask}"
                + (AttrHasRecord(i) ? "*" : "") + " ");
        return sb.ToString();
    }

    // ADR-004: past HB, like a plain binding. An attributed variable younger
    // than the newest choice point (or catch frame) is discarded by whatever
    // would restore it; trailing it anyway grows the trails without bound in
    // deterministic code.
    private void TrailAttrChange(int homeAddr, int moduleId, int oldValue)
    {
        if (homeAddr >= _hb) return;
        int logIndex = _attrTrailLog.Count;
        _attrTrailLog.Add((homeAddr, moduleId, oldValue));
        AttrLogMirrorAppend(logIndex, homeAddr);
        EnsureExtraTrailCapacity(1);
        Diagnostics.CommitTrace.Note(CellsAllocated,
            Diagnostics.CommitTrace.Kind.Trail,
            (int)TrailType.AttrModify, _extraTrailTop);
        _extraTrail[_extraTrailTop++] = new ExtraTrailEntry
        {
            Type = TrailType.AttrModify,
            HeapIdx = logIndex,
            BindingTrailMarker = _bindingTrailTop,
        };
    }

    /// <summary>
    /// Restores all bindings recorded after <paramref name="targetTop"/>, leaving the binding
    /// trail at exactly that depth. Each rolled-back cell becomes a self-pointing REF again.
    /// Use this only when no <see cref="ExtraTrailEntry"/> entries are involved — otherwise
    /// call <see cref="UnwindTrails"/> for the interleaved version required by ADR-004.
    /// </summary>
    public void UnwindBindingTrail(int targetTop)
    {
        if (targetTop < 0 || targetTop > _bindingTrailTop)
            throw new ArgumentOutOfRangeException(nameof(targetTop));
        while (_bindingTrailTop > targetTop)
        {
            int idx = _bindingTrail[--_bindingTrailTop];
            _heap[idx] = Cell.UnboundVar(idx);
        }
    }

    /// <summary>
    /// Records a value-change entry on the extra trail. Use this when overwriting an
    /// already-bound cell whose previous value must survive backtracking. The
    /// <see cref="ExtraTrailEntry.BindingTrailMarker"/> captures the current binding-trail
    /// depth so <see cref="UnwindTrails"/> can interleave correctly with binding unwind.
    /// </summary>
    public void TrailValueChange(int heapIdx, Cell oldValue)
    {
        if (oldValue.Tag == Tag.AttVar)
            Diagnostics.AttVarCellTrace.Note(CellsAllocated, heapIdx,
                Diagnostics.AttVarCellTrace.Kind.Overwritten);
        EnsureExtraTrailCapacity(1);
        Diagnostics.CommitTrace.Note(CellsAllocated,
            Diagnostics.CommitTrace.Kind.Trail,
            (int)TrailType.ValueChange, _extraTrailTop);
        _extraTrail[_extraTrailTop++] = new ExtraTrailEntry
        {
            Type = TrailType.ValueChange,
            HeapIdx = heapIdx,
            OldValue = oldValue,
            BindingTrailMarker = _bindingTrailTop,
        };
    }

    /// <summary>
    /// Interleaved unwind of both trails back to the given target depths. Walks the extra
    /// trail in reverse; for each entry, first rolls back binding-trail entries down to
    /// the entry's <see cref="ExtraTrailEntry.BindingTrailMarker"/>, then applies the
    /// extra entry itself. Once the extra trail reaches <paramref name="extraTarget"/>,
    /// any remaining binding-trail entries above <paramref name="bindingTarget"/> are
    /// rolled back in a final pass.
    /// </summary>
    public void UnwindTrails(int bindingTarget, int extraTarget)
    {
        Diagnostics.CommitTrace.Note(CellsAllocated,
            Diagnostics.CommitTrace.Kind.Unwind, _extraTrailTop, extraTarget);
        if (bindingTarget < 0 || bindingTarget > _bindingTrailTop)
            throw new ArgumentOutOfRangeException(nameof(bindingTarget));
        if (extraTarget < 0 || extraTarget > _extraTrailTop)
            throw new ArgumentOutOfRangeException(nameof(extraTarget));

        while (_extraTrailTop > extraTarget)
        {
            ref var entry = ref _extraTrail[_extraTrailTop - 1];
            while (_bindingTrailTop > entry.BindingTrailMarker)
            {
                int idx = _bindingTrail[--_bindingTrailTop];
                _heap[idx] = Cell.UnboundVar(idx);
            }
            ProcessExtraUnwind(entry);
            _extraTrailTop--;
        }
        while (_bindingTrailTop > bindingTarget)
        {
            int idx = _bindingTrail[--_bindingTrailTop];
            _heap[idx] = Cell.UnboundVar(idx);
        }
    }

    /// <summary>Puts the cells bound or overwritten since the two trail marks
    /// back to what they held at the marks, unwinding nothing: the cursors
    /// start at the trail tops and move down to the marks in the order
    /// <see cref="UnwindTrails"/> would take, and what each cell holds now
    /// goes on <paramref name="held"/> for <see cref="RestoreViewedCells"/>.
    /// Called again with lower marks it goes on from the cursors, so a walk
    /// over nested catch frames pays for each entry once. A catch resolution
    /// tests its catcher as it was when the catch began (ISO 7.8.9) while the
    /// machine stays where the throw left it.</summary>
    public void ViewCellsAsOf(int bindingMark, int extraMark, ref int bindingCursor, ref int extraCursor,
        List<(int Index, Cell Held)> held)
    {
        while (extraCursor > extraMark)
        {
            ref var entry = ref _extraTrail[extraCursor - 1];
            int marker = Math.Max(entry.BindingTrailMarker, bindingMark);
            while (bindingCursor > marker)
            {
                int idx = _bindingTrail[--bindingCursor];
                held.Add((idx, _heap[idx]));
                _heap[idx] = Cell.UnboundVar(idx);
            }
            if (entry.Type == TrailType.ValueChange)
            {
                held.Add((entry.HeapIdx, _heap[entry.HeapIdx]));
                _heap[entry.HeapIdx] = entry.OldValue;
            }
            extraCursor--;
        }
        while (bindingCursor > bindingMark)
        {
            int idx = _bindingTrail[--bindingCursor];
            held.Add((idx, _heap[idx]));
            _heap[idx] = Cell.UnboundVar(idx);
        }
    }

    /// <summary>Undoes <see cref="ViewCellsAsOf"/>: every cell back to what
    /// it held, latest change last.</summary>
    public void RestoreViewedCells(List<(int Index, Cell Held)> held)
    {
        for (int i = held.Count - 1; i >= 0; i--)
            _heap[held[i].Index] = held[i].Held;
    }

    private void ProcessExtraUnwind(in ExtraTrailEntry entry)
    {
        switch (entry.Type)
        {
            case TrailType.ValueChange:
                _heap[entry.HeapIdx] = entry.OldValue;
                if (entry.OldValue.Tag == Tag.AttVar)
                    Diagnostics.AttVarCellTrace.Note(CellsAllocated, entry.HeapIdx,
                        Diagnostics.AttVarCellTrace.Kind.Restored);
                break;
            case TrailType.BigIntAlloc:
                // No producer since ADR-064 (a big integer is heap cells, reclaimed
                // by the heap top reset); the kind stays so the trail codes a wasm
                // module bakes do not shift.
                break;
            case TrailType.RationalAlloc:
                if (_rationalTable.Count > entry.HeapIdx)
                {
                    if (_memoryLimit > 0)
                        for (int r = entry.HeapIdx; r < _rationalTable.Count; r++)
                            _rationalBytes -= RationalBytes(_rationalTable[r]);
                    _rationalTable.RemoveRange(entry.HeapIdx, _rationalTable.Count - entry.HeapIdx);
                }
                break;
            case TrailType.MutableSet:
            {
                // entry.HeapIdx indexes _externalTrailLog. Unwind order is
                // LIFO, so this entry is the log's top; restore and truncate.
                var xlog = _externalTrailLog!;
                var (target, key, old, had) = xlog[entry.HeapIdx];
                target.RestoreExternal(key, old, had);
                xlog.RemoveRange(entry.HeapIdx, xlog.Count - entry.HeapIdx);
                break;
            }
            case TrailType.AttrModify:
                // entry.HeapIdx indexes _attrTrailLog, which records the
                // (attvar home, module, previous value) of one attribute
                // mutation. Restore the previous value, or remove the
                // module entirely when it was absent before (-1).
                {
                    var (home, mod, oldValue) = _attrTrailLog[entry.HeapIdx];
                    // The record may be gone: DropDeadAttrRecord removes it
                    // once the cell at home is no longer a live attributed
                    // variable, which is exactly when restoring an attribute
                    // value for it would mean nothing. Indexing regardless
                    // threw KeyNotFoundException out of the engine, where a
                    // Prolog program could reach it.
                    if (AttrHasRecord(home))
                    {
                        if (oldValue < 0) AttrRemove(home, mod);
                        else AttrSet(home, mod, oldValue);
                    }
                    // truncate the side log. entry.HeapIdx is the
                    // log index assigned at append time (TrailAttrChange),
                    // and extra-trail entries unwind strictly in reverse
                    // append order, so every log record at or above this
                    // index belongs to an entry already unwound (or dropped
                    // by a cut's CompactTrails, whose surviving entries keep
                    // their original — lower — indices). Without this the
                    // log grew unboundedly under clpfd labeling.
                    if (_attrTrailLog.Count > entry.HeapIdx)
                    {
                        // The image is dense and read only below the count,
                        // so dropping the tail needs no write of its own.
                        _attrTrailLog.RemoveRange(
                            entry.HeapIdx, _attrTrailLog.Count - entry.HeapIdx);
                        TrimDeadAttrLog();
                    }
                }
                break;
            case TrailType.CatchFrame:
                // Reverse a catch-frame stack operation. A push (recorded by
                // '$catch_begin') is undone by removing the top frame — by
                // the time this fires, every frame above it has already
                // been removed by its own entry. A deactivate (recorded by
                // '$catch_end') is undone by re-activating that frame, so
                // backtracking into a guarded goal restores its catcher.
                if (entry.OldValue.Data == CatchTrailReclaimed)
                    break;   // the frame went already, on a deterministic exit
                if (entry.OldValue.Data == CatchTrailPush)
                {
                    if (CatchDiag)
                        System.Console.Error.WriteLine($"[catch] undo-push recIdx={entry.HeapIdx} count={_catchFrames.Count}");
                    int top = _catchFrames.Count - 1;
                    if (top == _topActiveCatch) _topActiveCatch = _catchFrames[top].ActiveBelow;
                    _catchFrames.RemoveAt(top);
                }
                else
                {
                    if (CatchDiag)
                        System.Console.Error.WriteLine($"[catch] undo-deact idx={entry.HeapIdx} count={_catchFrames.Count}");
                    CatchFrame f = _catchFrames[entry.HeapIdx];
                    f.Active = true;
                    f.DeactivateRecord = -1;
                    _catchFrames[entry.HeapIdx] = f;
                    // Active again, so the scan has to be able to reach it.
                    if (entry.HeapIdx > _catchScanFrom) _catchScanFrom = entry.HeapIdx;
                    // Undone in the reverse order: everything above it is closed.
                    _topActiveCatch = entry.HeapIdx;
                }
                break;
            default:
                throw new InvalidOperationException(
                    $"Unwind not yet implemented for TrailType.{entry.Type}.");
        }
    }

    // ----- Unify -----

    /// <summary>
    /// Unifies the cells at <paramref name="aIdx"/> and <paramref name="bIdx"/>, dereferencing
    /// each first. Returns <c>true</c> on success, <c>false</c> on failure. On failure the
    /// caller is responsible for unwinding the trail back to the pre-unify state.
    /// </summary>
    /// <summary>Set by the depth guard inside the unify walk to request an
    /// escalated (pair-guarded) restart from the entry point. Never survives
    /// an entry call: consumed (or found clear) before it returns.</summary>
    private bool _unifyEscalate;

    /// <summary>The occurs_check flag, snapshotted at query setup:
    /// 0 = false (the default; unification is the rational-tree kind),
    /// 1 = true (sound unification — an occurs violation fails),
    /// 2 = error (an occurs violation raises representation_error(term)).
    /// Nonzero routes <see cref="Unify"/> through
    /// <see cref="UnifyWithOccursCheck"/> and arms the write-mode slot check
    /// in the unify-value stores.</summary>
    public byte OccursMode { get; set; }

    // True only while the flag (mode 2) is driving an occurs-checked
    // unification: an occurs violation then throws instead of failing.
    // The explicit unify_with_occurs_check/2 builtin never sets it — its
    // ISO contract is to fail, whatever the flag says.
    private bool _occursThrow;

    private void OccursViolation()
    {
        if (_occursThrow)
            throw new PrologRuntimeException("representation_error", "term") { Origin = ErrorOrigin.Engine };
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public bool Unify(int aIdx, int bIdx)
    {
        if (OccursMode != 0) return UnifyOccursFlagged(aIdx, bIdx);
        if (Unify(aIdx, bIdx, 0, null)) return true;
        if (!_unifyEscalate) return false;
        _unifyEscalate = false;
        return Escalated(aIdx, bIdx);
    }

    /// <summary>Pairs whose unification was put off because the term was
    /// deeper than the recursion is allowed to go. Heap index pairs, packed;
    /// pooled on the engine and empty between calls.</summary>
    private List<long>? _unifyDeferred;

    /// <summary>The escalated pass, plus the work list it fills. A pair put
    /// off at the depth limit is unified here at depth zero, and one of those
    /// may put off pairs of its own, so this runs until the list is empty:
    /// C# stack use is bounded by the limit however deep the term goes.
    ///
    /// <para>The mark makes it re-entrant. A unification reached from inside
    /// one (an attributed variable's hook) owns only what it pushed, and a
    /// failure unwinds to the mark rather than clearing the list under
    /// whoever is above.</para></summary>
    private bool Escalated(int aIdx, int bIdx)
    {
        var pairs = new HashSet<long>();
        int mark = _unifyDeferred?.Count ?? 0;
        try
        {
            if (!Unify(aIdx, bIdx, 0, pairs)) return false;
            while (_unifyDeferred is { } work && work.Count > mark)
            {
                long pending = work[^1];
                work.RemoveAt(work.Count - 1);
                if (!Unify((int)(pending >> 32), (int)(uint)pending, 0, pairs))
                    return false;
            }
            return true;
        }
        finally
        {
            if (_unifyDeferred is { } left && left.Count > mark)
                left.RemoveRange(mark, left.Count - mark);
        }
    }

    /// <summary>The occurs_check flag's route for general unification: the
    /// sound unifier, with mode 2 raising on an occurs violation instead of
    /// failing. The throw flag is scoped here so the explicit
    /// <c>unify_with_occurs_check/2</c> keeps its fail-only contract.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private bool UnifyOccursFlagged(int aIdx, int bIdx)
    {
        _occursThrow = OccursMode == 2;
        try { return UnifyWithOccursCheck(aIdx, bIdx); }
        finally { _occursThrow = false; }
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private bool UnifyCellsOccursFlagged(Cell ca, Cell cb)
    {
        _occursThrow = OccursMode == 2;
        try { return UnifyCellsWithOccursCheck(ca, cb); }
        finally { _occursThrow = false; }
    }

    /// <summary>C#-recursion depth past which plain unification escalates to
    /// the guarded (pair-set) mode. Typical terms never reach it and pay
    /// nothing; only deep nesting — or a cyclic pair, whose recursion would
    /// otherwise overflow the C# stack — escalates. Well below the
    /// stack-overflow point (same scheme as the standard-order comparator).</summary>
    private const int UnifyRecursionLimit = 512;

    /// <summary>List-spine iterations past which <see cref="UnifyLis"/>
    /// engages the pair guard: a cyclic spine loops forever without growing
    /// the C# stack, so the depth limit alone cannot catch it. High enough
    /// that real lists (under a million elements) never pay the guard.</summary>
    private const int UnifySpineGuardLimit = 1 << 20;

    // Guarded mode: `activePairs` holds every compound pair currently being
    // (or already) unified in this walk. Re-encountering a pair means the
    // equation is already in the system — assume it holds and move on
    // (rational-tree unification, the coinductive reading SWI implements:
    // X = f(X), Y = f(Y), X = Y is true). Pairs are kept, not removed, so
    // shared (DAG) subterms also unify once.
    private bool Unify(int aIdx, int bIdx, int depth, HashSet<long>? activePairs)
    {
        Profiler.Unify();
        if (depth >= UnifyRecursionLimit)
        {
            if (activePairs is null)
            {
                // Escalate by restart, not in place: a set created here only
                // covers this subtree — the recursion unwinds below the limit,
                // dives into the cycle again with a fresh empty set, and the
                // pair knowledge is lost forever (A=A*B, B=C*A*C, A=B hung
                // exactly so, oscillating around the limit). The entry point
                // re-runs the whole unification with the guard on from depth 0;
                // bindings already made are monotone (they re-unify via the
                // address shortcut or the pair set), so no rollback is needed.
                _unifyEscalate = true;
                return false;
            }
            // Already escalated, and the term is deeper than the C# stack can
            // be trusted with — a stack overflow cannot be caught, so it is
            // not an option. The pair goes on a work list the entry point
            // drains at depth 0, which is the mixed form: recursive while the
            // depth is known to be safe, an explicit stack past that.
            //
            // Deferring is sound because unification is confluent: which
            // equation you solve first cannot change the most general unifier,
            // nor whether the set is solvable at all. And the pair set is
            // append-only here (see below), so order cannot change what it
            // knows either.
            (_unifyDeferred ??= new List<long>())
                .Add(((long)aIdx << 32) | (uint)bIdx);
            return true;
        }
        int aAddr = Deref(aIdx);
        int bAddr = Deref(bIdx);
        if (aAddr == bAddr) return true;

        Cell aCell = _heap[aAddr];
        Cell bCell = _heap[bAddr];

        // Attributed variables participate in cross-tag
        // unification, so dispatch them before the plain-REF handling.
        if (aCell.Tag == Tag.AttVar || bCell.Tag == Tag.AttVar)
            return UnifyAttVar(aAddr, aCell, bAddr, bCell);

        if (aCell.Tag == Tag.Ref)
        {
            if (bCell.Tag == Tag.Ref)
                BindVarToVar(aAddr, bAddr);
            else
                BindVarToValue(aAddr, bAddr, bCell);
            return true;
        }
        if (bCell.Tag == Tag.Ref)
        {
            BindVarToValue(bAddr, aAddr, aCell);
            return true;
        }

        // PSTR participates in cross-tag unification (with LIS and the [] atom in particular),
        // so it must be dispatched before the strict tag-equality check.
        if (aCell.Tag == Tag.Pstr) return UnifyPstr(aAddr, bAddr);
        if (bCell.Tag == Tag.Pstr) return UnifyPstr(bAddr, aAddr);

        // Both bound, neither REF, neither PSTR.
        if (aCell.Tag != bCell.Tag) return false;
        return aCell.Tag switch
        {
            Tag.Atom => aCell.AsAtomId == bCell.AsAtomId,
            Tag.Int => aCell.AsInt == bCell.AsInt,
            Tag.Str => UnifyStr(aCell.AsHeapIndex, bCell.AsHeapIndex, depth, activePairs),
            Tag.Lis => UnifyLis(aCell.AsHeapIndex, bCell.AsHeapIndex, depth, activePairs),
            Tag.BigInt => BigIntEquals(aCell, bCell),
            Tag.Rational => _rationalTable[aCell.AsRationalId].Equals(_rationalTable[bCell.AsRationalId]),
            Tag.Foreign => ReferenceEquals(_foreignTable[aCell.AsForeignId], _foreignTable[bCell.AsForeignId]),
            Tag.Float => UnifyFloat(aCell, bCell),
            _ => throw new InvalidOperationException($"Unify reached cell with unexpected tag {aCell.Tag}."),
        };
    }

    /// <summary>
    /// Cell-based unification (ADR-017). Unifies two operand cells taken
    /// directly from registers / Y-slots / bytecode literals, without first
    /// copying an inline compound (Str/Lis) to a heap address — which is what
    /// the materialise-then-<see cref="Unify(int,int)"/> entry points used to
    /// do, re-copying a register-held structure on every <c>get_value</c> and
    /// quadratically under backtracking (the zebra regression that blocked
    /// ADR-017 phase 2). The structure's functor/args already live on the
    /// heap; only its tag rides in the operand cell, so binding a variable to
    /// it copies just the one tag cell into the variable's existing home
    /// (zero allocation), and unifying two compounds recurses on their heap
    /// args via the address-based path. Attributed variables and partial
    /// strings — which genuinely need both operands at heap addresses — fall
    /// back to materialise-then-Unify (rare; an inline operand there is
    /// copied once).
    /// </summary>
    private bool UnifyCells(Cell ca, Cell cb)
    {
        // occurs_check: the cell entry is the funnel for =/2 and every
        // builtin's unification — same routing as Unify(int, int).
        if (OccursMode != 0) return UnifyCellsOccursFlagged(ca, cb);
        var (a, aAddr) = ResolveOperand(ca);
        var (b, bAddr) = ResolveOperand(cb);
        if (aAddr >= 0 && aAddr == bAddr) return true;

        // AttVar / PSTR need heap addresses for both sides — defer to the
        // address-based path, materialising an inline operand if necessary.
        if (a.Tag is Tag.AttVar or Tag.Pstr || b.Tag is Tag.AttVar or Tag.Pstr)
        {
            int ha = aAddr >= 0 ? aAddr : MaterializeCell(a);
            int hb = bAddr >= 0 ? bAddr : MaterializeCell(b);
            return Unify(ha, hb);
        }

        if (a.Tag == Tag.Ref)            // a is an unbound variable at aAddr
        {
            if (b.Tag == Tag.Ref) BindVarToVar(aAddr, bAddr);
            else BindVarToCellValue(aAddr, b, bAddr);
            return true;
        }
        if (b.Tag == Tag.Ref)            // b is an unbound variable at bAddr
        {
            BindVarToCellValue(bAddr, a, aAddr);
            return true;
        }

        // Both bound values.
        if (a.Tag != b.Tag) return false;
        return a.Tag switch
        {
            Tag.Atom => a.AsAtomId == b.AsAtomId,
            Tag.Int => a.AsInt == b.AsInt,
            Tag.Str => GuardedUnifyStr(a.AsHeapIndex, b.AsHeapIndex),
            Tag.Lis => GuardedUnifyLis(a.AsHeapIndex, b.AsHeapIndex),
            Tag.BigInt => BigIntEquals(a, b),
            Tag.Rational => _rationalTable[a.AsRationalId].Equals(_rationalTable[b.AsRationalId]),
            Tag.Foreign => ReferenceEquals(_foreignTable[a.AsForeignId], _foreignTable[b.AsForeignId]),
            Tag.Float => UnifyFloat(a, b),
            _ => throw new InvalidOperationException($"UnifyCells reached unexpected tag {a.Tag}."),
        };
    }

    /// <summary>Resolves an operand cell to its effective (dereferenced) cell
    /// and heap home. A REF / ATTVAR is followed to its heap home (returning
    /// that address); any other cell is an inline value returned as-is with
    /// address -1 (its Str/Lis referents are reachable via its payload, so it
    /// needs no home of its own).</summary>
    private (Cell cell, int addr) ResolveOperand(Cell c)
    {
        if (c.Tag is Tag.Ref or Tag.AttVar)
        {
            int addr = Deref(c.AsHeapIndex);
            return (_heap[addr], addr);
        }
        return (c, -1);
    }

    /// <summary>Binds the unbound variable at <paramref name="varAddr"/> to a
    /// value cell. For a compound (Str/Lis) the variable receives a REF to the
    /// value's heap home when it has one, or the inline compound cell copied
    /// directly into its own home when it does not (zero allocation — the
    /// ADR-017 win); atomic values are copied in place.</summary>
    private void BindVarToCellValue(int varAddr, Cell value, int valueAddr)
    {
        if (value.Tag is Tag.Str or Tag.Lis)
            Bind(varAddr, valueAddr >= 0 ? Cell.Ref(valueAddr) : value);
        else
            Bind(varAddr, value);
    }

    /// <summary>Copies an inline value cell to a fresh heap slot and returns
    /// its address. Only used by <see cref="UnifyCells"/>'s AttVar/PSTR
    /// fallback for the rare case of an inline operand of that kind.</summary>
    private int MaterializeCell(Cell c)
    {
        int slot = AllocateHeap(1);
        _heap[slot] = c;
        return slot;
    }

    /// <summary>
    /// Unifies two compound (STR) terms. <paramref name="fA"/> and <paramref name="fB"/>
    /// are heap indices of functor cells (the payloads of their containing STR cells).
    /// Fails fast if the functor ids differ; otherwise recurses on each argument cell.
    ///
    /// <para>The recursion uses the C# stack, which is sufficient for the typical
    /// (shallow) depths produced by Prolog parsing. Pathologically deep terms — most
    /// notably long cons-cell lists, which is precisely why PSTR exists for strings —
    /// would warrant a future switch to an explicit push-down list.</para>
    /// </summary>
    private bool GuardedUnifyStr(int fA, int fB)
    {
        if (UnifyStr(fA, fB)) return true;
        if (!_unifyEscalate) return false;
        _unifyEscalate = false;
        return EscalatedStr(fA, fB);
    }

    private bool GuardedUnifyLis(int hA, int hB)
    {
        if (UnifyLis(hA, hB)) return true;
        if (!_unifyEscalate) return false;
        _unifyEscalate = false;
        return EscalatedLis(hA, hB);
    }

    // The same escalated pass as Escalated(int, int), entered at a compound
    // rather than at a pair of cells. Both drain the work list; see there.
    private bool EscalatedStr(int fA, int fB) => Escalated(fA, fB, str: true);

    private bool EscalatedLis(int hA, int hB) => Escalated(hA, hB, str: false);

    private bool Escalated(int a, int b, bool str)
    {
        var pairs = new HashSet<long>();
        int mark = _unifyDeferred?.Count ?? 0;
        try
        {
            if (!(str ? UnifyStr(a, b, 0, pairs) : UnifyLis(a, b, 0, pairs)))
                return false;
            while (_unifyDeferred is { } work && work.Count > mark)
            {
                long pending = work[^1];
                work.RemoveAt(work.Count - 1);
                if (!Unify((int)(pending >> 32), (int)(uint)pending, 0, pairs))
                    return false;
            }
            return true;
        }
        finally
        {
            if (_unifyDeferred is { } left && left.Count > mark)
                left.RemoveRange(mark, left.Count - mark);
        }
    }

    private bool UnifyStr(int fA, int fB, int depth = 0, HashSet<long>? activePairs = null)
    {
        int functorIdA = _heap[fA].AsFunctorId;
        int functorIdB = _heap[fB].AsFunctorId;
        if (functorIdA != functorIdB) return false;
        if (activePairs is not null
            && !activePairs.Add(PairKey(fA, fB)))
            return true;   // pair already in the system — rational-tree unify
        var (_, arity) = FunctorTable.Lookup(functorIdA);
        for (int i = 1; i <= arity; i++)
        {
            if (TryUnifyLeaf(fA + i, fB + i, out bool unified))
            {
                if (!unified) return false;
                continue;
            }
            if (!Unify(fA + i, fB + i, depth + 1, activePairs)) return false;
        }
        return true;
    }

    /// <summary>The pairs an argument of a compound usually holds, settled
    /// without entering <see cref="Unify(int, int, int, HashSet{long})"/>:
    /// the same cell, a plain unbound variable on either side, two atoms, two
    /// small integers. False leaves the pair to it: attributed variables,
    /// partial strings, compound pairs and the numbers kept off-cell. The
    /// cases and their order are Unify's own.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private bool TryUnifyLeaf(int aIdx, int bIdx, out bool unified)
    {
        int aAddr = Deref(aIdx);
        int bAddr = Deref(bIdx);
        unified = true;
        if (aAddr == bAddr) return true;
        Cell aCell = _heap[aAddr];
        Cell bCell = _heap[bAddr];
        if (aCell.Tag == Tag.Ref)
        {
            if (bCell.Tag == Tag.Ref) { BindVarToVar(aAddr, bAddr); return true; }
            if (bCell.Tag == Tag.AttVar) return false;
            BindVarToValue(aAddr, bAddr, bCell);
            return true;
        }
        if (bCell.Tag == Tag.Ref)
        {
            if (aCell.Tag == Tag.AttVar) return false;
            BindVarToValue(bAddr, aAddr, aCell);
            return true;
        }
        if (aCell.Tag != bCell.Tag) return false;
        if (aCell.Tag == Tag.Atom) { unified = aCell.AsAtomId == bCell.AsAtomId; return true; }
        if (aCell.Tag == Tag.Int) { unified = aCell.AsInt == bCell.AsInt; return true; }
        return false;
    }

    /// <summary>
    /// Unifies two cons cells. <paramref name="hA"/> and <paramref name="hB"/> are heap
    /// indices of head cells (the payloads of their containing LIS cells); the matching
    /// tail cells live immediately after.
    /// </summary>
    private bool UnifyLis(int hA, int hB, int depth = 0, HashSet<long>? activePairs = null)
    {
        // walk the list spine iteratively. The previous shape
        // (Unify head, then Unify tails re-entering UnifyLis) recursed one
        // C# frame per element, so a long list risked the stack overflow
        // acknowledged in UnifyStr's doc note. Heads still unify through
        // the normal recursive call (nesting depth, not spine length); the
        // tails are deref'd here and the loop continues while both remain
        // cons cells, delegating anything else to the general Unify.
        //
        // A cyclic spine loops here without growing the C# stack, so past
        // UnifySpineGuardLimit iterations the pair guard engages: a revisited
        // cons pair is an equation already in the system — rational-tree true.
        int spineIters = 0;
        while (true)
        {
            if (activePairs is not null
                && !activePairs.Add(PairKey(hA, hB)))
                return true;   // cyclic spine — rational-tree unify
            if (TryUnifyLeaf(hA, hB, out bool unified))
            {
                if (!unified) return false;
            }
            else if (!Unify(hA, hB, depth + 1, activePairs)) return false;
            int aAddr = Deref(hA + 1);
            int bAddr = Deref(hB + 1);
            if (aAddr == bAddr) { Profiler.Unify(); return true; }   // the tail Unify the recursion used to count
            Cell aCell = _heap[aAddr];
            Cell bCell = _heap[bAddr];
            if (aCell.Tag == Tag.Lis && bCell.Tag == Tag.Lis)
            {
                Profiler.Unify();   // the tail Unify the recursion used to count
                hA = aCell.AsHeapIndex;
                hB = bCell.AsHeapIndex;
                if (activePairs is null && ++spineIters >= UnifySpineGuardLimit)
                    activePairs = new HashSet<long>();
                continue;
            }
            return Unify(aAddr, bAddr, depth + 1, activePairs);
        }
    }

    /// <summary>Cell-based occurs-check unification (ADR-017) — the
    /// occurs-check counterpart of <see cref="UnifyCells"/>. Var-to-var and
    /// both-bound cases unify the operand cells directly without
    /// materialising; only binding a variable to an inline compound needs the
    /// value at a heap address (for <see cref="OccursIn"/>), so it
    /// materialises that one operand — rare, since occurs-check unification is
    /// itself rare (<c>unify_with_occurs_check/2</c>).</summary>
    private bool UnifyCellsWithOccursCheck(Cell ca, Cell cb)
    {
        var (a, aAddr) = ResolveOperand(ca);
        var (b, bAddr) = ResolveOperand(cb);
        if (aAddr >= 0 && aAddr == bAddr) return true;

        if (a.Tag is Tag.AttVar or Tag.Pstr || b.Tag is Tag.AttVar or Tag.Pstr)
        {
            int ha = aAddr >= 0 ? aAddr : MaterializeCell(a);
            int hb = bAddr >= 0 ? bAddr : MaterializeCell(b);
            return UnifyWithOccursCheck(ha, hb);
        }

        if (a.Tag == Tag.Ref)            // a is an unbound variable at aAddr
        {
            if (b.Tag == Tag.Ref) { BindVarToVar(aAddr, bAddr); return true; }
            int hb = bAddr >= 0 ? bAddr : MaterializeCell(b);
            if (OccursIn(aAddr, hb)) { OccursViolation(); return false; }
            BindVarToValue(aAddr, hb, _heap[hb]);
            return true;
        }
        if (b.Tag == Tag.Ref)            // b is an unbound variable at bAddr
        {
            int ha = aAddr >= 0 ? aAddr : MaterializeCell(a);
            if (OccursIn(bAddr, ha)) { OccursViolation(); return false; }
            BindVarToValue(bAddr, ha, _heap[ha]);
            return true;
        }

        if (a.Tag != b.Tag) return false;
        return a.Tag switch
        {
            Tag.Atom => a.AsAtomId == b.AsAtomId,
            Tag.Int => a.AsInt == b.AsInt,
            Tag.Str => RunOccursCheck(
                new OccursItem(OccursWork.Str, a.AsHeapIndex, b.AsHeapIndex)),
            Tag.Lis => RunOccursCheck(
                new OccursItem(OccursWork.Lis, a.AsHeapIndex, b.AsHeapIndex)),
            Tag.BigInt => BigIntEquals(a, b),
            Tag.Rational => _rationalTable[a.AsRationalId].Equals(_rationalTable[b.AsRationalId]),
            Tag.Foreign => ReferenceEquals(_foreignTable[a.AsForeignId], _foreignTable[b.AsForeignId]),
            Tag.Float => UnifyFloat(a, b),
            _ => throw new InvalidOperationException($"UnifyCellsWithOccursCheck reached unexpected tag {a.Tag}."),
        };
    }

    /// <summary>
    /// The occurs-check variant of <see cref="Unify"/> — ISO §8.2.2's
    /// <c>unify_with_occurs_check/2</c>. Identical to <see cref="Unify"/>
    /// except that before binding a variable to a compound term, it
    /// verifies that the variable's heap cell does not occur anywhere
    /// inside that term; if it does, the unification fails. This rules
    /// out the cyclic terms plain <c>=/2</c> would build (e.g.
    /// <c>X = f(X)</c>), at the cost of one structural walk per bind.
    /// </summary>
    public bool UnifyWithOccursCheck(int aIdx, int bIdx)
        => RunOccursCheck(new OccursItem(OccursWork.Pair, aIdx, bIdx));

    /// <summary>What the occurs-checked walk still owes. `Leave` is how a
    /// compound gets off the path it joined: pushed under its children, it
    /// runs when they are done, which is what a `finally` did when this
    /// descended the C# stack.</summary>
    private enum OccursWork : byte { Pair, Str, Lis, Leave }

    /// <summary>A queued step. The path key a Leave removes is the pair it
    /// names, so it is recomputed rather than carried: one field fewer in a
    /// struct copied on every push and pop.</summary>
    private readonly record struct OccursItem(OccursWork Kind, int A, int B)
    {
        public long PathKey => ((long)A << 32) | (uint)B;
    }

    /// <summary>The occurs-checked unification, on an explicit stack. How deep
    /// a term nests is the program's choice and a .NET stack overflow cannot
    /// be caught, so this may not spend a frame per level.
    ///
    /// <para>The work list rather than the deferral the plain unifier uses:
    /// this pair set is a path, removed on the way out, so a pair put off
    /// until later would no longer see the ancestors that make a cyclic term
    /// terminate. Enter and leave have to keep their nesting, and here they
    /// do -- a Leave item sits under the children of the compound that pushed
    /// it.</para></summary>
    private bool RunOccursCheck(OccursItem seed)
    {
        // Both scratch structures come into being only when something needs
        // them: the work list is pooled on the engine and the path set is not
        // built until a compound joins it, so `X = a` under the flag allocates
        // nothing, exactly as it did when this descended the C# stack. The
        // mark keeps the pooled list re-entrant, for a unification reached
        // from inside one through an attributed variable's hook.
        var work = _occursWork ??= new List<OccursItem>();
        int mark = work.Count;
        HashSet<long>? path = null;
        try
        {
            work.Add(seed);
            while (work.Count > mark)
            {
                OccursItem item = work[^1];
                work.RemoveAt(work.Count - 1);
                bool ok;
                switch (item.Kind)
                {
                    case OccursWork.Leave: path!.Remove(item.PathKey); continue;
                    case OccursWork.Pair:
                        ok = UnifyWithOccursCheck(item.A, item.B, ref path, work);
                        break;
                    case OccursWork.Str:
                        ok = EnterOccursStr(item.A, item.B, ref path, work);
                        break;
                    default:
                        ok = EnterOccursLis(item.A, item.B, ref path, work);
                        break;
                }
                if (!ok) return false;
            }
            return true;
        }
        finally
        {
            if (work.Count > mark) work.RemoveRange(mark, work.Count - mark);
        }
    }

    /// <summary>Pooled work list for the occurs-checked walk; empty between
    /// calls.</summary>
    private List<OccursItem>? _occursWork;

    private bool UnifyWithOccursCheck(
        int aIdx, int bIdx, ref HashSet<long>? path, List<OccursItem> work)
    {
        int aAddr = Deref(aIdx);
        int bAddr = Deref(bIdx);
        if (aAddr == bAddr) return true;

        Cell aCell = _heap[aAddr];
        Cell bCell = _heap[bAddr];

        // Attributed variables: the occurs check runs before the hook path
        // takes over — an attvar is a variable, and binding it into a term
        // it occurs in creates the same cycle a plain Ref would. Only the
        // attvar-vs-nonvar shapes can cycle; attvar-vs-var aliases safely.
        if (aCell.Tag == Tag.AttVar || bCell.Tag == Tag.AttVar)
        {
            if (aCell.Tag == Tag.AttVar
                && bCell.Tag is not (Tag.Ref or Tag.AttVar)
                && OccursIn(aAddr, bAddr))
            { OccursViolation(); return false; }
            if (bCell.Tag == Tag.AttVar
                && aCell.Tag is not (Tag.Ref or Tag.AttVar)
                && OccursIn(bAddr, aAddr))
            { OccursViolation(); return false; }
            return UnifyAttVar(aAddr, aCell, bAddr, bCell);
        }

        if (aCell.Tag == Tag.Ref)
        {
            if (bCell.Tag == Tag.Ref)
            {
                // Var-to-var binding is safe — no cycle possible.
                BindVarToVar(aAddr, bAddr);
                return true;
            }
            if (OccursIn(aAddr, bAddr)) { OccursViolation(); return false; }
            BindVarToValue(aAddr, bAddr, bCell);
            return true;
        }
        if (bCell.Tag == Tag.Ref)
        {
            if (OccursIn(bAddr, aAddr)) { OccursViolation(); return false; }
            BindVarToValue(bAddr, aAddr, aCell);
            return true;
        }

        if (aCell.Tag == Tag.Pstr) return UnifyPstr(aAddr, bAddr);
        if (bCell.Tag == Tag.Pstr) return UnifyPstr(bAddr, aAddr);

        if (aCell.Tag != bCell.Tag) return false;
        return aCell.Tag switch
        {
            Tag.Atom => aCell.AsAtomId == bCell.AsAtomId,
            Tag.Int => aCell.AsInt == bCell.AsInt,
            // Queued, not descended: the enclosing loop runs them.
            Tag.Str => Queue(OccursWork.Str, aCell.AsHeapIndex, bCell.AsHeapIndex, work),
            Tag.Lis => Queue(OccursWork.Lis, aCell.AsHeapIndex, bCell.AsHeapIndex, work),
            Tag.BigInt => BigIntEquals(aCell, bCell),
            Tag.Rational => _rationalTable[aCell.AsRationalId].Equals(_rationalTable[bCell.AsRationalId]),
            Tag.Foreign => ReferenceEquals(_foreignTable[aCell.AsForeignId], _foreignTable[bCell.AsForeignId]),
            Tag.Float => UnifyFloat(aCell, bCell),
            _ => throw new InvalidOperationException($"UnifyWithOccursCheck reached cell with unexpected tag {aCell.Tag}."),
        };
    }

    // The compound walk threads an active-pair set so unifying two cyclic
    // terms (X = f(X), Y = f(Y), unify_with_occurs_check(X, Y)) terminates:
    // re-entering a pair already on the walk's path succeeds — the pair is
    // the one being unified above us, and assuming it equal is the rational-
    // tree fixpoint (this engine's terms are rational trees; Trealla agrees).
    // The occurs check itself guards only the creation of new cycles: a
    // variable binding to a term it occurs in (OccursIn, on the Ref paths).
    private static bool Queue(OccursWork kind, int a, int b, List<OccursItem> work)
    {
        work.Add(new OccursItem(kind, a, b));
        return true;
    }

    /// <summary>Joins a compound pair to the path and queues its arguments.
    /// Re-entering a pair already on the path succeeds -- it is the pair being
    /// unified above us, and assuming it equal is the rational-tree fixpoint
    /// (this engine's terms are rational trees; Trealla agrees), which is what
    /// makes X = f(X), Y = f(Y), unify_with_occurs_check(X, Y) terminate. The
    /// occurs check itself guards only the creation of new cycles: a variable
    /// binding to a term it occurs in, on the Ref paths above.</summary>
    private bool EnterOccursStr(
        int fA, int fB, ref HashSet<long>? path, List<OccursItem> work)
    {
        int functorIdA = _heap[fA].AsFunctorId;
        int functorIdB = _heap[fB].AsFunctorId;
        if (functorIdA != functorIdB) return false;
        long pairKey = ((long)fA << 32) | (uint)fB;
        if (!(path ??= new HashSet<long>()).Add(pairKey)) return true;   // coinductive
        var (_, arity) = FunctorTable.Lookup(functorIdA);
        // Leave first so it runs last, and arguments in reverse so they run
        // left to right -- the order the recursive form unified them in, which
        // decides which of two failures is reported.
        work.Add(new OccursItem(OccursWork.Leave, fA, fB));
        for (int i = arity; i >= 1; i--)
            work.Add(new OccursItem(OccursWork.Pair, fA + i, fB + i));
        return true;
    }

    private bool EnterOccursLis(
        int hA, int hB, ref HashSet<long>? path, List<OccursItem> work)
    {
        long pairKey = ((long)hA << 32) | (uint)hB;
        if (!(path ??= new HashSet<long>()).Add(pairKey)) return true;   // coinductive
        work.Add(new OccursItem(OccursWork.Leave, hA, hB));
        work.Add(new OccursItem(OccursWork.Pair, hA + 1, hB + 1));
        work.Add(new OccursItem(OccursWork.Pair, hA, hB));
        return true;
    }

    /// <summary>True iff the variable cell at <paramref name="targetAddr"/>
    /// is structurally reachable from the (dereferenced) value at
    /// <paramref name="sourceAddr"/>. An already-CYCLIC source is not an
    /// occurrence: this engine's terms are rational trees, so binding a
    /// fresh variable to an existing cyclic term is sound (Trealla agrees) —
    /// the check only bars the variable from appearing inside the value.
    /// Walks the source iteratively over an explicit stack (no C#
    /// recursion) with a done set, so shared subterms are checked once and
    /// a cyclic source terminates instead of looping.</summary>
    /// <summary>occurs_check (the flag): the write-mode value-store gate.
    /// Writing an existing value into a structure a variable is already
    /// bound to is where a cyclic term is born — the slot itself occurs in
    /// the (dereferenced) value exactly when the store would close a cycle.
    /// True = store may proceed. Mode 1 answers false (the unification
    /// fails); mode 2 raises representation_error(term). A leaf value skips
    /// the walk, and mode 0 costs one byte compare.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public bool OccursAllowsStore(int slotAddr, Cell value)
    {
        if (OccursMode == 0 || !SlotOccursInValue(slotAddr, value)) return true;
        if (OccursMode == 2)
            throw new PrologRuntimeException("representation_error", "term") { Origin = ErrorOrigin.Engine };
        return false;
    }

    /// <summary>The post-store variant: the value already sits in the slot
    /// (a failing verdict backtracks, and the heap above the choice point
    /// is discarded wholesale, so nothing observes it). Callers guard on
    /// <see cref="OccursMode"/> themselves so the mode-off cost at the
    /// store sites is one byte test and no call.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public bool OccursAllowsStoredCell(int slotAddr)
        => OccursAllowsStore(slotAddr, _heap[slotAddr]);

    /// <summary>Whether <paramref name="slotAddr"/> occurs in the
    /// (dereferenced) <paramref name="value"/>. Serves both write-mode
    /// shapes: the slot of a structure under construction (store first,
    /// already bound), and a variable about to be bound (bind after
    /// store).</summary>
    internal bool SlotOccursInValue(int slotAddr, Cell value)
    {
        switch (value.Tag)
        {
            case Tag.Ref:
            case Tag.AttVar:
                return OccursIn(slotAddr, value.AsHeapIndex);
            case Tag.Lis:
                return OccursIn(slotAddr, value.AsHeapIndex)
                    || OccursIn(slotAddr, value.AsHeapIndex + 1);
            case Tag.Pstr:
                return OccursIn(slotAddr, ComputePstrTailIndex(value));
            case Tag.Str:
            {
                int fIdx = value.AsHeapIndex;
                var (_, arity) = FunctorTable.Lookup(_heap[fIdx].AsFunctorId);
                for (int i = 1; i <= arity; i++)
                    if (OccursIn(slotAddr, fIdx + i)) return true;
                return false;
            }
            default:
                return false;
        }
    }

    private bool OccursIn(int targetAddr, int sourceAddr)
    {
        var stack = new Stack<int>();
        HashSet<int>? done = null;
        stack.Push(sourceAddr);
        while (stack.Count > 0)
        {
            // The raw address is compared before dereferencing, and an
            // address at or past the heap top is skipped without a read:
            // during an incremental write-mode build the enclosing
            // structure's arity names arg slots that do not exist yet, and
            // the one just allocated (the slot under test) may hold no cell
            // at all. Matching by address needs neither.
            int raw = stack.Pop();
            if (raw == targetAddr) return true;
            if (raw >= _heapTop) continue;
            int addr = Deref(raw);
            if (addr == targetAddr) return true;
            Cell c = _heap[addr];
            switch (c.Tag)
            {
                case Tag.Str:
                {
                    int fIdx = c.AsHeapIndex;
                    if (!(done ??= new HashSet<int>()).Add(fIdx)) break;
                    int functorId = _heap[fIdx].AsFunctorId;
                    var (_, arity) = FunctorTable.Lookup(functorId);
                    for (int i = 1; i <= arity; i++) stack.Push(fIdx + i);
                    break;
                }
                case Tag.Lis:
                {
                    int hIdx = c.AsHeapIndex;
                    if (!(done ??= new HashSet<int>()).Add(hIdx)) break;
                    stack.Push(hIdx);
                    stack.Push(hIdx + 1);
                    break;
                }
                case Tag.Pstr:
                {
                    // PSTR characters are immediate ints — only the
                    // logical tail can carry a variable.
                    if (!(done ??= new HashSet<int>()).Add(addr)) break;
                    int tailIdx = ComputePstrTailIndex(c);
                    stack.Push(tailIdx);
                    break;
                }
                case Tag.AttVar:
                    // An attvar is a kind of variable; the comparison
                    // by address above covers the identity case.
                    // Attribute pairs live in a side table, not the
                    // heap, so we don't traverse them here — matching
                    // the standard occurs-check semantics.
                    break;
                // Atoms, Ints, Floats, BigInts, Strings, Foreigns: leaves.
            }
        }
        return false;
    }

    /// <summary>
    /// Unifies two FLOAT-tagged cells by reconstructing the double from each header and
    /// its paired INT cell and comparing the raw bit patterns. Bit-exact comparison gives
    /// NaN unifying with NaN (consistent with SWI-Prolog's <c>=/2</c>) and keeps +0.0 and
    /// -0.0 distinct (their bits differ even though <c>==</c> returns true).
    /// </summary>
    private bool UnifyFloat(Cell aHeader, Cell bHeader)
    {
        double a = Cell.DecodeFloat(aHeader, _heap[aHeader.FloatPairedIndex]);
        double b = Cell.DecodeFloat(bHeader, _heap[bHeader.FloatPairedIndex]);
        // Value equality, so -0.0 unifies with 0.0 (IEEE: -0.0 == 0.0),
        // matching ==/2's value comparison (`number_chars(0.0, "-0.0")` must
        // succeed). The NaN clause keeps a NaN unifying with a NaN — value
        // `==` is false for NaN, but there is conceptually one NaN in Prolog.
        return a == b || (double.IsNaN(a) && double.IsNaN(b));
    }

    /// <summary>
    /// Unifies a PSTR (at <paramref name="pstrAddr"/>) with any other dereferenced cell.
    /// An empty PSTR is logically just its tail value; non-empty PSTRs can only match a
    /// LIS (character-by-character decomposition) or another PSTR. Anything else fails —
    /// including the empty-list atom against a non-empty PSTR.
    /// </summary>
    private bool UnifyPstr(int pstrAddr, int otherAddr)
    {
        Cell pstrHdr = _heap[pstrAddr];
        int length = pstrHdr.AsPstrLength;

        if (length == 0)
        {
            int tailIdx = ComputePstrTailIndex(pstrHdr);
            return Unify(tailIdx, otherAddr);
        }

        Cell otherCell = _heap[otherAddr];
        return otherCell.Tag switch
        {
            Tag.Pstr => UnifyPstrPstr(pstrAddr, otherAddr),
            Tag.Lis => UnifyPstrLis(pstrAddr, otherAddr),
            _ => false,
        };
    }

    /// <summary>
    /// Unifies two PSTRs, segment by segment. Compares the first <c>min(aLen, bLen)</c>
    /// code units pairwise; on equal length the two stored tails meet, on a length
    /// mismatch the shorter's stored tail meets a virtual slice of the longer from the
    /// shorter's length onward. Where both continue packed (a lazy-concatenation chain)
    /// the loop goes on in place; anything else goes through one Unify, the slice
    /// written to the heap only then.
    ///
    /// <para>A loop, not a recursion per segment: a chain is as long as the program
    /// made it, and a C# frame per link was an uncatchable stack overflow.</para>
    /// </summary>
    private bool UnifyPstrPstr(int aAddr, int bAddr)
    {
        Cell aHdr = _heap[aAddr];
        Cell bHdr = _heap[bAddr];
        // Two cyclic chains loop here without growing the C# stack, so past
        // UnifySpineGuardLimit iterations the pair guard engages, as in
        // UnifyLis: a revisited pair of segments is an equation already in
        // the system — rational-tree true.
        int spineIters = 0;
        HashSet<long>? seen = null;
        while (true)
        {
            if (seen is not null)
            {
                if (!seen.Add((PstrPosition(aHdr) << 32) | PstrPosition(bHdr))) return true;
            }
            else if (++spineIters >= UnifySpineGuardLimit) seen = new HashSet<long>();
            Profiler.Unify();   // the Unify per segment the recursion used to count
            int aLen = aHdr.AsPstrLength;
            int bLen = bHdr.AsPstrLength;

            // [a,b,c] and [97,98,99] are different lists. An empty segment carries
            // no elements, so its presentation says nothing and must not decide.
            if (aLen > 0 && bLen > 0 && aHdr.AsPstrKind != bHdr.AsPstrKind)
                return false;

            if (aLen > bLen)
            {
                (aHdr, bHdr) = (bHdr, aHdr);
                (aLen, bLen) = (bLen, aLen);
            }

            for (int i = 0; i < aLen; i++)
            {
                if (GetPstrCodeUnit(aHdr, i) != GetPstrCodeUnit(bHdr, i))
                    return false;
            }

            int aTail = Deref(ComputePstrTailIndex(aHdr));
            Cell aTailCell = _heap[aTail];

            if (aLen == bLen)
            {
                int bTail = Deref(ComputePstrTailIndex(bHdr));
                Cell bTailCell = _heap[bTail];
                if (aTailCell.Tag == Tag.Pstr && aTailCell.AsPstrLength > 0
                    && bTailCell.Tag == Tag.Pstr && bTailCell.AsPstrLength > 0)
                {
                    aHdr = aTailCell;
                    bHdr = bTailCell;
                    continue;
                }
                return Unify(aTail, bTail);
            }

            // A virtual slice of B from position aLen: the same buffer (no copy),
            // B's tail position by layout.
            int absoluteStart = bHdr.AsPstrOffset + aLen;
            Cell slice = Cell.Pstr(bLen - aLen,
                bHdr.AsPstrBufferIndex + absoluteStart / Cell.PstrCodeUnitsPerBuffer,
                absoluteStart % Cell.PstrCodeUnitsPerBuffer,
                bHdr.AsPstrKind, bHdr.AsPstrIsAstral);
            if (aTailCell.Tag == Tag.Pstr && aTailCell.AsPstrLength > 0)
            {
                aHdr = aTailCell;
                bHdr = slice;
                continue;
            }
            return Unify(aTail, MaterializeCell(slice));
        }
    }

    /// <summary>
    /// Unifies a non-empty PSTR with a cons cell, walking the packed text and the
    /// cons spine in lockstep: no C# frame and no heap cell per element. A cons head
    /// that is a plain variable binds to the element outright (an atomic cell needs
    /// no slot), a bound immediate compares, and an attributed variable or a packed
    /// head takes the general path through one materialised element, since a wakeup
    /// names the value by heap index. When the text runs out its stored tail meets
    /// the rest of the cons list through one Unify, unless both go on (a chain
    /// against more cons cells), which continues the loop; when the cons list runs
    /// out first the remaining slice is written to the heap once and meets the cons
    /// tail the same way.
    ///
    /// <para>Heads are code points: a supplementary character (above U+FFFF)
    /// is one element spanning two packed units, joined by
    /// <see cref="PstrHeadCodePoint"/>.</para>
    /// </summary>
    private bool UnifyPstrLis(int pstrAddr, int lisAddr)
    {
        Cell hdr = _heap[pstrAddr];
        int headIdx = _heap[lisAddr].AsHeapIndex;
        // A cyclic chain against a cyclic cons list loops here without growing
        // the C# stack, so past UnifySpineGuardLimit iterations the pair guard
        // engages, as in UnifyLis: a revisited (element, cons cell) pair is an
        // equation already in the system — rational-tree true.
        int spineIters = 0;
        HashSet<long>? seen = null;
        while (true)
        {
            if (seen is not null)
            {
                if (!seen.Add((PstrPosition(hdr) << 32) | (uint)headIdx)) return true;
            }
            else if (++spineIters >= UnifySpineGuardLimit) seen = new HashSet<long>();
            Profiler.Unify();   // the Unify per element the recursion used to count
            int cp = PstrHeadCodePoint(hdr, out int span);
            Cell element = PstrHeadCell(hdr.AsPstrKind, cp);
            int headAddr = Deref(headIdx);
            Cell head = _heap[headAddr];
            if (head.Tag == Tag.Ref)
                Bind(headAddr, element);
            else if (head.Tag == element.Tag)
            {
                if (head.Tag == Tag.Int ? head.AsInt != element.AsInt
                                        : head.AsAtomId != element.AsAtomId)
                    return false;
            }
            else if (head.Tag is Tag.AttVar or Tag.Pstr)
            {
                if (!Unify(MaterializeCell(element), headAddr)) return false;
            }
            else return false;

            int consTail = Deref(headIdx + 1);
            Cell consTailCell = _heap[consTail];
            if (hdr.AsPstrLength == span)
            {
                int stored = Deref(ComputePstrTailIndex(hdr));
                Cell storedCell = _heap[stored];
                if (storedCell.Tag == Tag.Pstr && storedCell.AsPstrLength > 0
                    && consTailCell.Tag == Tag.Lis)
                {
                    hdr = storedCell;
                    headIdx = consTailCell.AsHeapIndex;
                    continue;
                }
                return Unify(stored, consTail);
            }

            int absoluteStart = hdr.AsPstrOffset + span;
            hdr = Cell.Pstr(hdr.AsPstrLength - span,
                hdr.AsPstrBufferIndex + absoluteStart / Cell.PstrCodeUnitsPerBuffer,
                absoluteStart % Cell.PstrCodeUnitsPerBuffer,
                hdr.AsPstrKind, hdr.AsPstrIsAstral);
            if (consTailCell.Tag == Tag.Lis)
            {
                headIdx = consTailCell.AsHeapIndex;
                continue;
            }
            return Unify(MaterializeCell(hdr), consTail);
        }
    }

    /// <summary>A packed element's identity for the spine guards: its code-unit
    /// position in the heap. A buffer index is a heap index, so positions in
    /// different segments never coincide; below 2^32, so two pack into a key.</summary>
    private static long PstrPosition(Cell hdr)
        => hdr.AsPstrBufferIndex * (long)Cell.PstrCodeUnitsPerBuffer + hdr.AsPstrOffset;

    /// <summary>Young-to-old binding of two unbound variables (ADR-004). The variable with the
    /// higher heap index is bound to a REF pointing at the older one, so the bound cell will
    /// be discarded automatically if the heap is later truncated past the older variable.</summary>
    private void BindVarToVar(int aAddr, int bAddr)
    {
        if (aAddr == bAddr) return;
        if (aAddr < bAddr)
            Bind(bAddr, Cell.Ref(aAddr));
        else
            Bind(aAddr, Cell.Ref(bAddr));
    }

    /// <summary>Unifies when at least one side is an attributed
    /// variable. Three cases:
    /// <list type="bullet">
    /// <item>attvar + plain unbound REF — the plain variable binds to
    /// the attvar, which survives carrying its attributes.</item>
    /// <item>attvar + attvar — the younger binds to the older and the
    /// younger's attributes merge onto the older's record; a module
    /// present on both must have unifiable values.</item>
    /// <item>attvar + bound value — the attvar binds to the value, and
    /// a wakeup is queued so the next goal boundary runs the module's
    /// <c>verify_attributes/4</c> hook.</item>
    /// </list></summary>
    private bool UnifyAttVar(int aAddr, Cell aCell, int bAddr, Cell bCell)
    {
        bool aAtt = aCell.Tag == Tag.AttVar;
        bool bAtt = bCell.Tag == Tag.AttVar;

        if (aAtt && bAtt)
        {
            int olderAddr = aAddr < bAddr ? aAddr : bAddr;
            int youngerAddr = aAddr < bAddr ? bAddr : aAddr;
            if (!MergeAttributes(youngerAddr, olderAddr)) return false;
            // The younger variable is the one being bound (to the
            // older); queue its modules' hooks with the older variable
            // as the "other" term.
            QueueAttrWakeups(youngerAddr, olderAddr);
            BindAttVarToValue(youngerAddr, olderAddr, Cell.Ref(olderAddr));
            return true;
        }

        int attAddr = aAtt ? aAddr : bAddr;
        int otherAddr = aAtt ? bAddr : aAddr;
        Cell otherCell = aAtt ? bCell : aCell;

        if (otherCell.Tag == Tag.Ref)
        {
            // Plain unbound variable binds to the attvar — the attvar
            // (with its attributes) survives. Nothing is bound to a
            // value, so no hook fires; a normal trailed Bind is right.
            Bind(otherAddr, Cell.Ref(attAddr));
            return true;
        }

        // attvar + bound value: queue the attvar's modules' hooks (with
        // the value as the "other" term), then bind. The interpreter
        // runs the queued hooks at the next goal boundary.
        QueueAttrWakeups(attAddr, otherAddr);
        BindAttVarToValue(attAddr, otherAddr, otherCell);
        return true;
    }

    /// <summary>Queues one unify-hook wakeup per attribute module
    /// carried by the attributed variable at
    /// <paramref name="attvarHome"/>, recording the term it was bound
    /// to (<paramref name="otherIdx"/>). A no-op when the variable
    /// carries no attributes.</summary>
    /// <para>Called from the head-matching ops too (<c>get_struct</c>,
    /// <c>get_list</c> and their unify-cursor twins): binding an attributed
    /// variable by matching a clause head against it is a binding like any
    /// other, and used not to wake anything — so a <c>freeze/2</c> on a
    /// variable that a callee's head decomposed never fired.</para>
    private void QueueAttrWakeups(int attvarHome, int otherIdx)
    {
        AttrQueueWakeups(attvarHome, otherIdx, ref _pendingWakeups);
    }

    /// <summary>Queues the goal at <paramref name="goalIdx"/> behind the
    /// wakeups pending so far, as a <c>'$lazy'</c> item: the driver calls it
    /// once the hooks queued before it have run. A builtin that bound an
    /// attributed variable and must go on only after its hooks continues in
    /// the goal (docs/design/builtin-continues-after-wakeups.md). The item
    /// belongs to the binding at <paramref name="home"/>: a backtrack that
    /// undoes it drops the goal as it drops the hooks.</summary>
    public void QueueWakeGoal(int goalIdx, int home)
        => _pendingWakeups.Add((LazyAttrModuleId, goalIdx, goalIdx, home));

    /// <summary><see cref="QueueWakeGoal(int, int)"/> for a goal that belongs
    /// to the binding of the last wakeup queued: a unification's bindings are
    /// undone together. There is one pending.</summary>
    public void QueueWakeGoal(int goalIdx)
        => QueueWakeGoal(goalIdx, _pendingWakeups[_pendingWakeups.Count - 1].AttvarHome);

    /// <summary>True when attribute hooks are queued and waiting to run.
    /// The interpreter checks this at every goal boundary.</summary>
    public bool HasPendingWakeups => _pendingWakeups.Count > 0;

/// <summary>Set by the bytecode interpreter so Tier-1 IL code can run
    /// pending <c>verify_attributes</c> wakeups through the interpreter's
    /// goal-running machinery (which the IL delegate, holding only an
    /// <see cref="Activation"/>, cannot reach directly). Returns false when a
    /// hook failed.</summary>
    internal Func<bool>? Tier1WakeupFlusher { get; set; }

    /// <summary>Tier-1 IL cut support. A cut is a goal boundary:
    /// any wakeup queued by the IL clause body (e.g. binding a clpfd attvar
    /// in the head, then a neck cut) must run before the cut commits, or a
    /// failing constraint has no surviving choice point to backtrack into —
    /// the same unsoundness the bytecode interpreter had to fix.
    /// The IL emit calls this immediately before <see cref="NeckCut"/> /
    /// <see cref="CutToLevel"/>; a false result means a wakeup failed and the
    /// caller must branch to its fail label instead of cutting. The
    /// <c>_pendingWakeups.Count</c> fast path keeps the overwhelmingly common
    /// no-wakeup case (every non-attvar program) to a single field read.
    ///
    /// <para>Future (deferred, kept on purpose): this runtime guard costs
    /// ~1-2.5 ns per IL cut even when no attribute hook exists. It could be
    /// elided entirely by gating the IL emission on
    /// <see cref="HasAnyAttributeHook"/> at promotion time (zero cost for
    /// non-attvar IL programs). That was not done because it needs a
    /// soundness-critical invariant — the IL promotion cache must be
    /// invalidated whenever any consult first defines
    /// <c>verify_attributes/4</c> (not just UseClpfd/UseClpr), or a predicate
    /// promoted before a custom hook loaded would silently skip the flush. The
    /// ~ns-per-cut cost is below the wall-clock noise floor and only applies to
    /// opt-in Tier-1 IL, so the simple always-on runtime guard wins for now.</para>
    /// </summary>
    /// <param name="running">The name of the code that drains
    /// (<see cref="RunningArtifact"/>), or 0 to leave the one there is.</param>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public bool FlushWakeupsForIlCut(int running)
    {
        if (_pendingWakeups.Count == 0) return true;
        // Named here and not by the caller: with nothing pending it costs nothing.
        if (running != 0) _ilArtifact = running;
        return Tier1WakeupFlusher is null || Tier1WakeupFlusher();
    }

    /// <summary>Discards every queued wakeup. Called by the interpreter
    /// on backtracking — wakeups belong to the abandoned computation.</summary>
    public void ClearPendingWakeups() => _pendingWakeups.Clear();

    /// <summary>The number of queued wakeups — snapshot before a trial
    /// unification so <see cref="TruncatePendingWakeups"/> can discard the
    /// wakeups the trial queued after its bindings are unwound.</summary>
    public int PendingWakeupCount => _pendingWakeups.Count;

    /// <summary>Discards the wakeups queued after <paramref name="count"/>
    /// was captured. A trial unification (<c>\=/2</c>, <c>dif/2</c>) unwinds
    /// its bindings, so running the hooks it queued would fire
    /// <c>verify_attributes/4</c> for bindings that no longer exist.</summary>
    public void TruncatePendingWakeups(int count)
    {
        _pendingWakeups.Truncate(count);
    }

    /// <summary>The saved machine state a trial unification must restore.
    /// Returned by <see cref="BeginTrialUnify"/> and consumed by
    /// <see cref="EndTrialUnify"/> — the caller may materialise the live
    /// bindings in between (which <see cref="EndTrialUnify"/> then rolls
    /// back).</summary>
    public readonly struct TrialUnifyScope
    {
        internal readonly int HeapTop, BindingTrail, ExtraTrail, Hb, Wakeups;
        internal TrialUnifyScope(int heapTop, int bindingTrail, int extraTrail,
            int hb, int wakeups)
        {
            HeapTop = heapTop; BindingTrail = bindingTrail; ExtraTrail = extraTrail;
            Hb = hb; Wakeups = wakeups;
        }
    }

    /// <summary>Trial-unifies registers <paramref name="regA"/> and
    /// <paramref name="regB"/>, leaving the bindings in place so the caller
    /// can read the unifier (e.g. materialise each bound variable's value).
    /// The caller must call <see cref="EndTrialUnify"/> with the returned
    /// <paramref name="scope"/> to roll the bindings back. Returns false when
    /// the terms cannot unify — in which case the rollback is done here and
    /// <paramref name="scope"/> must not be used. On success,
    /// <paramref name="boundVars"/> holds the distinct heap addresses of the
    /// pre-existing variables (plain or attributed) the trial bound.</summary>
    public bool BeginTrialUnify(int regA, int regB,
        out List<int> boundVars, out TrialUnifyScope scope)
    {
        scope = new TrialUnifyScope(_heapTop, _bindingTrailTop, _extraTrailTop,
            _hb, _pendingWakeups.Count);

        // Hb at the heap top makes every trial binding trail — even to "old"
        // variables — which is both what the unwind needs and what lets the
        // trail double as the record of which variables the trial bound.
        SetHb(_heapTop);
        bool unified = UnifyRegisters(regA, regB);

        boundVars = new List<int>();
        if (!unified)
        {
            EndTrialUnify(scope);
            return false;
        }

        var seen = new HashSet<int>();
        for (int i = scope.BindingTrail; i < _bindingTrailTop; i++)
        {
            int addr = _bindingTrail[i];
            if (addr < scope.HeapTop && seen.Add(addr)) boundVars.Add(addr);
        }
        // Attributed variables bind via a ValueChange entry carrying the
        // original ATTVAR cell, not a plain binding-trail address.
        for (int i = scope.ExtraTrail; i < _extraTrailTop; i++)
        {
            ref var e = ref _extraTrail[i];
            if (e.Type == TrailType.ValueChange && e.OldValue.Tag == Tag.AttVar
                && e.HeapIdx < scope.HeapTop && seen.Add(e.HeapIdx))
                boundVars.Add(e.HeapIdx);
        }
        return true;
    }

    /// <summary>Rolls back a trial unification begun by
    /// <see cref="BeginTrialUnify"/>: bindings, heap top, Hb and any
    /// attribute-hook wakeups the trial queued.</summary>
    public void EndTrialUnify(TrialUnifyScope scope)
    {
        UnwindTrails(scope.BindingTrail, scope.ExtraTrail);
        SetHeapTop(scope.HeapTop);
        SetHb(scope.Hb);
        TruncatePendingWakeups(scope.Wakeups);
    }

    /// <summary>Trial-unifies the terms in registers <paramref name="regA"/>
    /// and <paramref name="regB"/>, then rolls everything back — bindings,
    /// heap top, Hb and any attribute-hook wakeups the trial queued. Returns
    /// false when the terms cannot unify. When they can,
    /// <paramref name="unifierVars"/> receives the distinct heap addresses of
    /// every real variable participating in the unifier: the variables the
    /// trial bound plus the unbound variables inside the values they were
    /// bound to. Both sides matter — a <c>dif/2</c> suspension attributes
    /// every one of them, because a plain variable aliasing to an attributed
    /// one fires no hook (the attvar survives), so leaving the value-side
    /// variable plain would let the pair become identical silently. An empty
    /// list means the terms are already identical.</summary>
    public bool TrialUnifyCollectingBoundVars(int regA, int regB,
        out List<int> unifierVars)
        => TrialUnifyCollectingBoundVars(
            regA, regB, out unifierVars, out _, out _);

    /// <summary>As above, and — when the unifier turns out to be a single
    /// binding — the variable it binds and the value it binds it to.
    ///
    /// <para>That pair is the whole unifier, so for <c>dif/2</c> it is the
    /// whole constraint: knowing it here means the caller does not have to
    /// unify a second time to find it out. The value is handed back as the
    /// cell, captured while the binding is still live and reused as-is
    /// afterwards — unification binds variables to terms that already exist,
    /// so the cell still denotes the same term once the trial is unwound, with
    /// no copying and no loss of identity. A value reaching above the trial's
    /// heap mark is refused (<paramref name="soleVarAddr"/> stays -1): nothing
    /// the caller may keep should point at heap the unwind takes back.</para>
    /// </summary>
    public bool TrialUnifyCollectingBoundVars(int regA, int regB,
        out List<int> unifierVars, out int soleVarAddr, out Cell soleValue)
    {
        soleVarAddr = -1;
        soleValue = default;
        if (!BeginTrialUnify(regA, regB, out unifierVars, out var scope))
            return false;
        if (unifierVars.Count == 1)
        {
            int v = unifierVars[0];
            Cell value = GetHeap(v);
            bool pointsIntoTheTrial = value.Tag is Tag.Ref or Tag.AttVar or Tag.Str or Tag.Lis
                && value.AsHeapIndex >= scope.HeapTop;
            if (!pointsIntoTheTrial) { soleVarAddr = v; soleValue = value; }
        }

        // Value-side variables — walked before the unwind, while the
        // bindings are still in place. The walk appends to unifierVars.
        // Separate visited set for structure cells: a var home can be a
        // list-pair head slot, and sharing the set would skip that pair.
        var seen = new HashSet<int>(unifierVars);
        var visited = new HashSet<int>();
        var pending = new Stack<Cell>();
        int boundCount = unifierVars.Count;
        for (int i = 0; i < boundCount; i++)
            CollectUnboundVars(GetHeap(unifierVars[i]), scope.HeapTop,
                unifierVars, seen, visited, pending);

        EndTrialUnify(scope);
        return true;
    }

    /// <summary>Appends to <paramref name="into"/> the distinct unbound
    /// variables (plain or attributed) reachable from <paramref name="cell"/>
    /// that live below <paramref name="heapLimit"/>. The shared visited set
    /// also stops cyclic terms.
    ///
    /// <para>The walk carries its own stack rather than the C# one. What it
    /// walks is the value side of a unification, which is user data of any
    /// length, and a frame per list element turned a long enough list into an
    /// uncatchable crash. The stack comes from the caller, which reuses one
    /// across the variables of a single unifier.</para></summary>
    private void CollectUnboundVars(Cell cell, int heapLimit,
        List<int> into, HashSet<int> seen, HashSet<int> visited, Stack<Cell> pending)
    {
        pending.Push(cell);
        while (pending.Count > 0)
        {
            Cell c = pending.Pop();
            bool unbound = false;
            while (c.Tag == Tag.Ref)
            {
                int addr = Deref(c.AsHeapIndex);
                Cell at = GetHeap(addr);
                if (at.Tag == Tag.Ref && at.AsHeapIndex == addr)
                {
                    if (addr < heapLimit && seen.Add(addr)) into.Add(addr);
                    unbound = true;
                    break;
                }
                c = at;
            }
            if (unbound) continue;
            switch (c.Tag)
            {
                case Tag.AttVar:
                    int va = c.AsHeapIndex;
                    if (va < heapLimit && seen.Add(va)) into.Add(va);
                    break;
                case Tag.Str:
                    int fIdx = c.AsHeapIndex;
                    if (!visited.Add(fIdx)) break;
                    var (_, arity) = FunctorTable.Lookup(GetHeap(fIdx).AsFunctorId);
                    // Pushed in reverse so popping takes the arguments left to
                    // right, which is the order the variables are collected in.
                    for (int i = arity - 1; i >= 0; i--)
                        pending.Push(GetHeap(fIdx + 1 + i));
                    break;
                case Tag.Lis:
                    int h = c.AsHeapIndex;
                    if (!visited.Add(h)) break;
                    pending.Push(GetHeap(h + 1));
                    pending.Push(GetHeap(h));
                    break;
            }
        }
    }

    /// <summary>Returns the queued wakeups and empties the queue. The
    /// interpreter drains them at a goal boundary, building a
    /// <c>verify_attributes/4</c> goal per entry and meta-calling it in
    /// this (live) engine so the hooks see the real attributed
    /// variables.</summary>
    /// <summary>Every entry whose attributed variable is still bound — the
    /// wake's reason survived. Backtracking does not clear the queue: an
    /// interposed failure of a younger computation must not eat the wake of a
    /// binding that survives it (the promoted-length freeze loss). It drops
    /// the entries whose binding it undid instead (<see cref="DropDeadWakeups"/>),
    /// and this filter repeats the check for the paths that unwind without it.</summary>
    public IReadOnlyList<(int Module, int AttrValueIdx, int OtherIdx)> TakePendingWakeups()
    {
        var taken = new List<(int, int, int)>(_pendingWakeups.Count);
        for (int i = 0; i < _pendingWakeups.Count; i++)
        {
            var (m, v, o, home) = _pendingWakeups[i];
            if (WakeHomeStillBound(home))
                taken.Add((m, v, o));
        }
        _pendingWakeups.Clear();
        return taken;
    }

    /// <summary>Drops the queued wakes whose binding a backtrack just undid.
    /// Runs right after the heap top is restored, before anything is allocated
    /// over a discarded home: a home the heap grows over again can hold a
    /// bound cell that has nothing to do with the wake. A load's retirement
    /// mark stays (ADR-049, point 14).</summary>
    private void DropDeadWakeups()
    {
        int kept = 0;
        for (int i = 0; i < _pendingWakeups.Count; i++)
            if (_pendingWakeups[i].AttvarHome == RetirementHome
                || WakeHomeStillBound(_pendingWakeups[i].AttvarHome))
                _pendingWakeups[kept++] = _pendingWakeups[i];
        _pendingWakeups.Truncate(kept);
    }

    // An undone binding leaves its home past the heap top, attributed again,
    // or a plain unbound variable when the promotion was undone as well.
    private bool WakeHomeStillBound(int home)
    {
        if (home >= _heapTop) return false;
        Cell c = _heap[home];
        return c.Tag != Tag.AttVar && c.Data != Cell.UnboundVar(home).Data;
    }

    /// <summary>Binds the attributed variable at <paramref name="attAddr"/>
    /// to <paramref name="valueCell"/>. Unlike a plain bind this trails
    /// a <see cref="TrailType.ValueChange"/> carrying the original
    /// ATTVAR cell, so backtracking restores the attributed variable
    /// (not a bare unbound REF).</summary>
    /// <summary>A <c>verify_attributes/3</c> hook receives a proxy standing
    /// for the variable the unifier already bound. Once the hook accepts,
    /// the proxy becomes what that variable became: bound to the same term,
    /// trailed, waking nothing. Left attributed, it would outlive the hook
    /// as a live constraint the top level reports; and a goal the hook
    /// returned that names it sees the value, as it would the variable.</summary>
    public void SettleWakeProxy(int proxyAddr, int otherIdx)
    {
        int home = Deref(proxyAddr);
        if (_heap[home].Tag != Tag.AttVar) return;
        int otherHome = Deref(otherIdx);
        if (otherHome == home) return;
        Cell other = _heap[otherHome];
        BindAttVarToValue(home, otherHome,
            other.Tag is Tag.Ref or Tag.AttVar ? Cell.Ref(otherHome) : other);
    }

    private void BindAttVarToValue(int attAddr, int valueAddr, Cell valueCell)
    {
        Cell newCell = valueCell.Tag is Tag.Str or Tag.Lis or Tag.Pstr
            ? Cell.Ref(valueAddr)
            : valueCell;
        // Untrailed, nothing restores the attributed variable: its record is
        // dead now (the queued wakeups already hold its values).
        if (attAddr < _hb) TrailValueChange(attAddr, _heap[attAddr]);
        else AttrDropRecord(attAddr);
        _heap[attAddr] = newCell;
    }

    /// <summary>Copies every attribute of the attributed variable at
    /// <paramref name="fromAddr"/> onto the one at <paramref name="toAddr"/>.
    /// A module the destination lacks is added outright. A module both
    /// carry is resolved differently depending on whether the program
    /// defines a <c>verify_attributes/4</c> hook:
    /// <list type="bullet">
    /// <item>No hook — the hookless merge rule: the two values
    /// must unify, or the whole unification fails.</item>
    /// <item>Hook present — the destination keeps its own value and the
    /// hook (run from the queued wakeup) owns the merge. Pre-unifying
    /// here would fail before the hook could run, which is wrong for a
    /// constraint library whose variables carry different domains.</item>
    /// </list></summary>
    private bool MergeAttributes(int fromAddr, int toAddr)
    {
        int fromHome = Deref(fromAddr);
        int toHome = Deref(toAddr);
        if (_heap[fromHome].Tag != Tag.AttVar || _heap[toHome].Tag != Tag.AttVar)
            return true;
        // The source pairs come out as a snapshot: the Unify below cannot
        // mutate them, but iterating a record we may also be reading is
        // fragile, and the funnel hands out copies for exactly that reason.
        foreach (var (moduleId, fromValueIdx) in AttrPairsAt(fromHome))
        {
            int toValueIdx = AttrValueAt(toHome, moduleId);
            if (toValueIdx < 0)
            {
                TrailAttrChange(toHome, moduleId, -1);
                AttrSet(toHome, moduleId, fromValueIdx);
            }
            else if (ModuleHasHook(moduleId))
            {
                // The hook owns this shared module's merge — leave the
                // destination value untouched; the queued wakeup runs
                // verify_attributes/4, which reads both sides.
            }
            else if (!Unify(toValueIdx, fromValueIdx))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Binds an unbound variable to a bound value. For compound-valued cells
    /// (STR / LIS / PSTR) the variable receives a REF pointing at the value's heap
    /// position; for atomic values the cell is copied in place (ADR-002 binding policy).</summary>
    private void BindVarToValue(int varAddr, int valueAddr, Cell valueCell)
    {
        if (valueCell.Tag is Tag.Str or Tag.Lis or Tag.Pstr)
            Bind(varAddr, Cell.Ref(valueAddr));
        else
            Bind(varAddr, valueCell);
    }

}
