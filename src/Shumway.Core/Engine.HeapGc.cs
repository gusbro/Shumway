namespace Shumway.Core;

/// <summary>
/// ADR-016 — order-preserving sliding mark-compact collector for the
/// <see cref="_heap"/> <see cref="Cell"/> array. Reclaims unreachable
/// cells by reachability, independently of the choice-point stack: open
/// choice points no longer pin garbage, only genuinely reachable state
/// survives. Called at engine safe points (see the watermark hook and
/// <c>garbage_collect/0</c>).
///
/// <para>First cut: attributed variables are out of scope —
/// the collector bails (no-op) when any attvar state is present, which
/// is always safe. Attvar relocation (the attr table keyed by home
/// index, the attr-modify side log, pending wakeups) is a follow-up.</para>
/// </summary>
public sealed partial class Activation
{
    // Scratch buffers reused across collections to avoid per-GC churn. The
    // marks are a bitmap, one bit per heap cell, and the forwarding map is
    // the count of marked cells before each 64-cell word (see GcForwarding):
    // computing it and sliding the live cells cost the words and the live
    // cells, not every cell the heap holds.
    private ulong[]? _gcBits;
    private int[]? _gcPrefix;
    // Cells newly marked since the current mark began — the root-attribution
    // probe reads deltas of this to charge retained cells to specific roots.
    private int _gcMarkCount;
    private int[]? _gcWork;

    /// <summary>The forwarding map of one collection (ADR-016). A live cell at
    /// <c>p</c> moves to the number of live cells below it: the prefix count
    /// of its word plus a popcount inside the word. Valid for <c>p</c> in
    /// <c>[0, OldTop]</c>, the top itself mapping to the new live count.</summary>
    private readonly struct GcForwarding
    {
        public readonly ulong[] Bits;
        public readonly int[] Prefix;
        public readonly int OldTop;

        public GcForwarding(ulong[] bits, int[] prefix, int oldTop)
        {
            Bits = bits;
            Prefix = prefix;
            OldTop = oldTop;
        }

        [System.Runtime.CompilerServices.MethodImpl(
            System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public int Of(int p)
        {
            int w = p >> 6;
            ulong below = Bits[w] & ((1UL << (p & 63)) - 1);
            return Prefix[w] + System.Numerics.BitOperations.PopCount(below);
        }

        [System.Runtime.CompilerServices.MethodImpl(
            System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool Marked(int p) => (Bits[p >> 6] & (1UL << (p & 63))) != 0;
    }

    /// <summary>The mark bitmap sized and cleared for a heap of
    /// <paramref name="oldTop"/> cells; one word past the last cell so a
    /// boundary at the top has a word.</summary>
    private ulong[] GcMarkBits(int oldTop)
    {
        int words = (oldTop >> 6) + 1;
        ulong[] bits = _gcBits is { } b && b.Length >= words ? b : (_gcBits = new ulong[words + (words >> 2) + 16]);
        System.Array.Clear(bits, 0, words);
        return bits;
    }

    private static int GcCountMarked(ulong[] bits, int oldTop)
    {
        int words = (oldTop >> 6) + 1, live = 0;
        for (int w = 0; w < words; w++) live += System.Numerics.BitOperations.PopCount(bits[w]);
        return live;
    }
    // ADR-053: which foreign ids the trace reached, this collection. Filled
    // by GcMarkReferents' Foreign case -- the only place a foreign cell is
    // ever looked at -- and read once by the sweep.
    private bool[]? _gcForeignLive;
    // ADR-053: and the same for the rational side table, whose own
    // reclamation only fires on backtracking and so does nothing in the
    // deterministic loop an embedded system lives in. (A big integer is heap
    // cells since ADR-064 and needs no such set.)
    private bool[]? _gcRationalLive;

    /// <summary>ADR-053: clears the per-collection sets of reached side-table
    /// ids. Each is sized to its table, so a program that never makes one of
    /// these allocates nothing and its sweep has nothing to do.</summary>
    private void ResetSideTableLiveSets()
    {
        ResetLiveSet(ref _gcForeignLive, _foreignTable.Count);
        ResetLiveSet(ref _gcRationalLive, _rationalTable.Count);
    }

    private static void ResetLiveSet(ref bool[]? set, int n)
    {
        if (n == 0) return;
        if (set is null || set.Length < n) set = new bool[System.Math.Max(n, 16)];
        else System.Array.Clear(set, 0, n);
    }
    // mark-phase state for the de-closured GcMarkCell /
    // GcMarkReferents (they were closure-capturing locals invoked through
    // Action<int> / Action<Cell> — a delegate call per register / stack
    // slot / trail entry per collection). Valid only inside CollectHeap.
    private int _gcWorkTop;
    private int _gcOldTop;

    // Adaptive auto-collection threshold (cells). Starts at the config
    // value; after each collection it is raised to twice the surviving
    // live size so a genuinely large live set does not re-trigger every
    // goal. 0 disables automatic collection.
    private int _gcThreshold;
    private bool _gcStressMode;

    /// <summary>Mark-phase hook for roots the engine itself cannot see —
    /// heap references held by higher layers (the embedding's
    /// query-variable index table, the global-variable store, …). The
    /// engine invokes it with two primitives: <c>markCell(int)</c> keeps
    /// the cell at a heap index alive; <c>markReferents(Cell)</c> marks
    /// what a value cell points at. Implementations must enumerate every
    /// heap index / cell they hold so it is neither collected nor left
    /// dangling after compaction.</summary>
    public System.Action<System.Action<int>, System.Action<Cell>>? OnGcMark { get; set; }

    /// <summary>Relocate-phase counterpart of <see cref="OnGcMark"/>,
    /// invoked after compaction with <c>relocIndex(int)</c> (old heap
    /// index → new), <c>relocCell(Cell)</c> (rewrites a value cell's
    /// heap-index payload) and <c>relocBoundary(int)</c> (old heap-TOP
    /// boundary → new; boundaries range over [0, oldTop] inclusive, one
    /// past the last cell — a debugger's saved allocation points need this
    /// form, ADR-035 D5+). Implementations must write the relocated
    /// indices / cells back into their own storage.</summary>
    public System.Action<System.Func<int, int>, System.Func<Cell, Cell>,
        System.Func<int, int>>? OnGcRelocate { get; set; }

    /// <summary>When true, <see cref="MaybeCollectHeap"/> collects at
    /// every safe point — the ADR-016 fuzz mode used to validate
    /// relocation against every query shape in the test suite.</summary>
    public bool GcStressMode
    {
        get => _gcStressMode;
        set { _gcStressMode = value; UpdateGcDiagActive(); }
    }

    // single "any diag knob set" flag, maintained at the
    // places _gcStressMode / _gcOnlyAt / _gcUpTo are written (this setter
    // + DiagReadGcOverrides), so the steady-state MaybeCollectHeap check
    // is one volatile read + one fused compare instead of five sequential
    // field tests per safe point.
    private bool _gcDiagActive;

    private void UpdateGcDiagActive()
    {
        _gcDiagActive = _gcStressMode || _gcOnlyAt >= 0 || _gcUpTo >= 0;
        RearmSafePointLimit();
    }

    // The one value a safe point compares the heap top with: the collection
    // threshold while nothing else is pending, 0 (every safe point due) while
    // a cancellation, a deadline, a request from another thread or a diag
    // mode is. Volatile: a loop of compiled code must not hold it in a
    // register across iterations, or a cancellation would never reach it.
    private volatile int _safePointLimit = int.MaxValue;

    /// <summary>Sets the limit from the state the query thread owns, then
    /// looks again at what other threads set: written before the read, the
    /// limit cannot overwrite a request that arrived meanwhile, since the
    /// request lowers the limit after it sets its flag.</summary>
    private void RearmSafePointLimit()
    {
        _safePointLimit = _gcThreshold > 0 ? _gcThreshold : int.MaxValue;
        Interlocked.MemoryBarrier();
        if (_cancelRequested || _deadlineAt != 0 || _safePointRequests != 0 || _gcDiagActive
            || _staleSnapshotReached || _trailsGrew)
            _safePointLimit = 0;
    }

    // ADR-023: this activation can still run code of a dynamic predicate's
    // snapshot that a mutation evicted. Volatile: the engine sets it from the
    // thread that mutates.
    private volatile bool _staleSnapshotReached;
    private int _staleSnapshotVisits;
    // Doubles while a recheck finds the snapshot still in use: a choice point
    // in it may outlive a long loop, and each recheck walks the stacks.
    private int _staleSnapshotRecheckAfter = StaleSnapshotRecheckFirst;

    /// <summary>ADR-023: whether a call, a continuation or a choice point of
    /// this activation is in the compiled snapshot of a dynamic predicate that
    /// changed since. While it is, every safe point is due, and the one in
    /// front of a snapshot's jump to its own entry sends the call through the
    /// dispatch loop (<see cref="SelfTailSafePoint"/>). Set by the engine.</summary>
    public bool StaleSnapshotReached
    {
        get => _staleSnapshotReached;
        set
        {
            if (value && !_staleSnapshotReached) _staleSnapshotRecheckAfter = StaleSnapshotRecheckFirst;
            _staleSnapshotReached = value;
            if (value) _safePointLimit = 0;
        }
    }

    /// <summary>Asks the engine, every so many safe points, whether
    /// <see cref="StaleSnapshotReached"/> still holds. Set by the engine.</summary>
    public Action<Activation>? StaleSnapshotRecheck { get; set; }

    private const int StaleSnapshotRecheckFirst = 1024;
    private const int StaleSnapshotRecheckLast = 1 << 20;

    /// <summary>Called at engine safe points (goal boundaries — see the
    /// interpreter's dispatch / resume-marker sites) to run a collection
    /// when heap occupancy has crossed the adaptive watermark. A no-op
    /// when auto-collection is disabled and stress mode is off. Safe for
    /// both tiers: at a goal boundary all live heap references are in the
    /// engine (registers / Y slots / choice points / trails); Tier-1 IL
    /// keeps the same WAM state in the engine arrays (its CLR locals are
    /// intra-instruction temporaries holding nothing across these points).</summary>
    // Bisection: when SHUMWAY_GC_AT=N is set, collect at exactly the Nth
    // safe point (single shot) so a corrupting collection can be pinned
    // down by binary search over N. -1 disables.
    private int _gcOnlyAt = -1;
    private int _gcUpTo = -1;
    private int _gcSafePointCount;

    /// <summary>Total safe points seen — diagnostic for GC bisection.</summary>
    public int GcSafePointCount => _gcSafePointCount;

    // Cooperative cancellation (theme 2): the embedding layer sets this from a
    // CancellationToken; the interpreter observes it the next time the heap GC
    // watermark is crossed inside MaybeCollectHeap (not every goal — see the
    // note there) and aborts the query by throwing OperationCanceledException,
    // which propagates to the host (it is not a Prolog ball, so catch/3 never
    // intercepts it). Checking only at the already-paid-for watermark keeps the
    // common per-goal path free; the trade-off is that a heap-bounded loop is
    // not cancellable. volatile so a request from another thread is seen
    // promptly.
    private volatile bool _cancelRequested;

    // A cancelled query is still torn down: the cleanups of the
    // setup_call_cleanup scopes it abandons run after the request was seen,
    // through calls that are safe points. Teardown sets the request aside so
    // they are not cancelled in turn, and drops one that arrives during it.
    // The gate keeps a request from another thread from interleaving with
    // that; safe points still read only _cancelRequested.
    private readonly object _cancelGate = new();
    private bool _tearingDown;

    /// <summary>Requests that the running query abort at the next heap GC
    /// watermark crossing (a query that allocates no heap is not cancellable).
    /// Thread-safe; the engine that observes it throws
    /// <see cref="OperationCanceledException"/>. Ignored once the query is
    /// being torn down.</summary>
    public void RequestCancellation()
    {
        lock (_cancelGate)
        {
            if (!_tearingDown)
            {
                _cancelRequested = true;
                _safePointLimit = 0;
            }
        }
    }

    /// <summary>The query is over and its leftover cleanups are about to run:
    /// a pending or later cancellation request no longer applies.</summary>
    public void BeginTeardown()
    {
        lock (_cancelGate)
        {
            _tearingDown = true;
            _cancelRequested = false;
        }
        RearmSafePointLimit();
    }

    /// <summary>Clears a pending cancellation request (e.g. before reusing an
    /// engine).</summary>
    public void ClearCancellation()
    {
        _cancelRequested = false;
        RearmSafePointLimit();
    }

    /// <summary>True once <see cref="RequestCancellation"/> has been called and
    /// not yet cleared.</summary>
    public bool IsCancellationRequested => _cancelRequested;

    // Backtrack-path cancellation throttle. A backtrackable-BUILTIN loop
    // (`between(_,_,_), fail` / `repeat, fail`) re-satisfies through a builtin
    // choice point and never crosses a call-boundary MaybeCollectHeap, so it
    // would be uncancellable. TryBacktrack calls BacktrackSafePoint when popping
    // such a choice point — but it only reads the (volatile) cancel flag once
    // every BacktrackCancelInterval pops. The per-pop cost is a single
    // non-volatile decrement + a predicted-not-taken branch, so it is negligible;
    // cancellation latency is bounded to a few thousand pops (microseconds).
    // Clause-backtracking loops re-satisfy via Call and are already cancellable
    // there, so they never reach this and pay nothing.
    private const int BacktrackCancelInterval = 4096;
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)] public int _backtrackCancelCountdown = BacktrackCancelInterval;

    // call_with_timeout/2,3 deadlines, checked at the same safe points as
    // cancellation — which is what lets `(repeat, fail)` time out: it grows no
    // heap and never crosses a call boundary, so only the backtrack poll sees
    // it. A stack, because the calls nest; the effective deadline is the
    // earliest, so an inner call can tighten the budget but never extend past
    // a promise an outer one already made.
    private long[] _deadlines = new long[4];
    private int _deadlineCount;
    private long _deadlineAt;   // 0 = none active; the earliest of the stack

    /// <summary>Starts a deadline <paramref name="seconds"/> from now.</summary>
    public void PushDeadline(double seconds)
    {
        if (_deadlineCount == _deadlines.Length)
            System.Array.Resize(ref _deadlines, _deadlineCount * 2);
        long at = System.Environment.TickCount64 + (long)(seconds * 1000.0);
        _deadlines[_deadlineCount++] = at;
        if (_deadlineAt == 0 || at < _deadlineAt) _deadlineAt = at;
        RearmSafePointLimit();
    }

    /// <summary>Ends the innermost deadline. Idempotent on an empty stack so an
    /// unwinding path can pop without first proving it pushed.</summary>
    public void PopDeadline()
    {
        if (_deadlineCount == 0) return;
        _deadlineCount--;
        // Recompute rather than restore: the popped one may not have been the
        // earliest (an outer, tighter deadline still governs).
        _deadlineAt = 0;
        for (int i = 0; i < _deadlineCount; i++)
            if (_deadlineAt == 0 || _deadlines[i] < _deadlineAt)
                _deadlineAt = _deadlines[i];
        RearmSafePointLimit();
    }

    /// <summary>True while any <c>call_with_timeout</c> is in progress.</summary>
    public bool HasDeadline => _deadlineAt != 0;

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void CheckDeadline()
    {
        if (System.Environment.TickCount64 < _deadlineAt) return;
        // A bare ball, not an error/2: call_with_timeout/2 in the prelude
        // catches it and rethrows it as timeout(Goal), which is the only
        // shape a program should ever see.
        throw new PrologRuntimeException("$timeout_expired") { Origin = ErrorOrigin.Engine };
    }

    /// <summary>Cheap cancellation poll for the backtrackable-builtin resume
    /// path — see <see cref="RequestCancellation"/>. Throttled by a counter so
    /// the volatile flag is read only periodically; throws
    /// <see cref="OperationCanceledException"/> when a cancellation is pending.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public void BacktrackSafePoint()
    {
        if (--_backtrackCancelCountdown > 0) return;
        _backtrackCancelCountdown = BacktrackCancelInterval;
        if (_cancelRequested) ThrowQueryCancelled();
        if (_deadlineAt != 0) CheckDeadline();
    }

    /// <summary>A safe point for an operation waiting on the outside world: raises what
    /// a cancellation or the time limit asks for.</summary>
    public void WaitSafePoint()
    {
        if (_cancelRequested) ThrowQueryCancelled();
        if (_deadlineAt != 0) CheckDeadline();
    }

    /// <summary>The half of <see cref="BacktrackSafePoint"/> after the
    /// countdown reached zero, for generated code that decrements the
    /// countdown itself (ADR-060).</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public void BacktrackSafePointDue()
    {
        _backtrackCancelCountdown = BacktrackCancelInterval;
        if (_cancelRequested) ThrowQueryCancelled();
        if (_deadlineAt != 0) CheckDeadline();
    }

    /// <summary><see cref="BacktrackSafePoint"/> at a retry the engine makes itself,
    /// with the whole machine state in the activation: it also serves an atom
    /// collection's mark. Not for compiled code: a guard loop keeps heap indices in
    /// locals no trace reaches (ADR-031), and a region keeps registers in locals
    /// (ADR-060).</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public void RetrySafePoint()
    {
        if (--_backtrackCancelCountdown > 0) return;
        BacktrackSafePointDue();
        if ((_safePointRequests & SafePointAtomMark) != 0) TakeAtomMarkRequest();
    }

    // hot/cold split: each safe point inlines to the heap top against the
    // limit, and everything that can do work (cancellation, the deadline,
    // requests from other threads, diag modes, the collection and its re-arm)
    // is the NoInlining slow body's.
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void MaybeCollectHeap()
    {
        Diagnostics.AreaTrace.Note(CellsAllocated, _stackTop, _b, _heapTop);
        // One compare: the limit is below the heap top whenever a
        // cancellation, a deadline, a request from another thread, a diag mode
        // or a collection is due (RearmSafePointLimit).
        if (_heapTop < _safePointLimit) return;
        SafePointDue();
    }

    // WAM X registers are caller-saved: at a call boundary the live ones are
    // exactly the callee's arguments, and after a return none are (the caller
    // reloads from Y slots). A stale high register would otherwise root a
    // dead structure for the rest of the query — the classic "one register
    // pins 400k cells" retention. -1 = unknown provenance, scan the whole
    // bank (the safe default every legacy caller keeps).
    private int _gcLiveRegisterBound = -1;

    /// <summary>False once compiled IL can be on this activation's logical
    /// stack. The precise live-register bound assumes the WAM caller-saved
    /// discipline -- at a call boundary the live X registers are exactly the
    /// callee's arguments -- and REGION-compiled IL does not keep that
    /// promise: a body-once region holds values in X across a call of
    /// smaller arity (a bare `true` inside an if-then-else, with the next
    /// goal's structure already built beside it). A bound taken there lets
    /// the sliding compaction move a structure a live register still points
    /// at. Under IL every bounded safe point therefore scans the full bank;
    /// pure Tier-0 keeps the precise bound and the retention fix it
    /// carries.</summary>
    public bool GcPreciseRegisterBounds { get; set; } = true;

    /// <summary>Whether <see cref="MaybeCollectHeapAtCall"/> has anything to
    /// do. Compiled code tests this and makes the call only then (ADR-060).</summary>
    public bool CallSafePointDue
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get =>
#if SHUMWAY_DIAG
        true;
#else
        _heapTop >= _safePointLimit;
#endif
    }

    /// <summary>Safe point at a call boundary where the callee's functor is
    /// in hand: only its arguments are live registers. Same steady-state cost
    /// as <see cref="MaybeCollectHeap"/> — the arity lookup happens on the
    /// collection path only.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public void MaybeCollectHeapAtCall(int functorId)
    {
        // The Tier-0 half of the area trace. A call is the densest point
        // both tiers reach, and the sampler compiles away without the
        // diag symbol, so the steady-state path is unchanged.
        Diagnostics.AreaTrace.Note(CellsAllocated, _stackTop, _b, _heapTop);
        if (_heapTop < _safePointLimit) return;
        SafePointDueAtCall(functorId);
    }

    /// <summary><see cref="MaybeCollectHeap"/> and
    /// <see cref="MaybeCollectHeapAtCall"/> where no compiled method of a
    /// dynamic predicate's snapshot is running unseen: in Tier-0's loop, in
    /// the code of a static predicate. ADR-023's recheck may run there.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void MaybeCollectHeapRechecking()
    {
        Diagnostics.AreaTrace.Note(CellsAllocated, _stackTop, _b, _heapTop);
        if (_heapTop < _safePointLimit) return;
        SafePointDueRechecking();
    }

    /// <inheritdoc cref="MaybeCollectHeapRechecking"/>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public void MaybeCollectHeapAtCallRechecking(int functorId)
    {
        Diagnostics.AreaTrace.Note(CellsAllocated, _stackTop, _b, _heapTop);
        if (_heapTop < _safePointLimit) return;
        SafePointDueAtCallRechecking(functorId);
    }

    /// <summary>Safe point at a dispatch whose target may be a resume marker
    /// (functor recoverable — precise) or a raw code address (not — the
    /// conservative full-bank scan stands in).</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void MaybeCollectHeapAtDispatch(int target)
    {
        Diagnostics.AreaTrace.Note(CellsAllocated, _stackTop, _b, _heapTop);
        if (_heapTop < _safePointLimit) return;
        SafePointDueAtDispatch(target);
    }

    /// <summary>Safe point where a callee has just Proceeded back: no X
    /// register is live — the resuming caller reloads from its frame.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void MaybeCollectHeapAtReturn()
    {
        Diagnostics.AreaTrace.Note(CellsAllocated, _stackTop, _b, _heapTop);
        if (_heapTop < _safePointLimit) return;
        SafePointDueAtReturn();
    }

    // A safe point the limit sent here: what is pending, in the order the
    // checks always ran (cancellation, the deadline, requests from other
    // threads, then the collection), and the limit re-armed after.
    private bool SafePointPending()
    {
        // Cooperative cancellation: checked at every safe point, not only at
        // the watermark, or a heap-light loop could not be cancelled.
        if (_cancelRequested)
            ThrowQueryCancelled();
        if (_deadlineAt != 0)
            CheckDeadline();
        // Work other threads ask of this activation (RequestDebugArm, an atom
        // collection's mark): done on its own thread, at a goal boundary.
        if (_safePointRequests != 0)
            ApplySafePointRequests();
        if (_trailsGrew && _gcInhibit == 0) CompactGrownTrails();
        bool collect = _gcDiagActive || (_gcThreshold > 0 && _heapTop >= _gcThreshold);
        if (!collect)
        {
            if (_releaseDue) ReleaseUnused();
            RearmSafePointLimit();
        }
        return collect;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void SafePointDue()
    {
        if (!SafePointPending()) return;
        try { MaybeCollectHeapSlow(); }
        finally { RearmSafePointLimit(); }
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void SafePointDueAtCall(int functorId)
    {
        if (!SafePointPending()) return;
        try { MaybeCollectHeapSlowAtCall(functorId); }
        finally { RearmSafePointLimit(); }
    }

    /// <summary>ADR-023: the due safe point in front of the jump a dynamic
    /// predicate's snapshot makes to its own entry, which compiled code calls
    /// when <see cref="CallSafePointDue"/>. True when the jump must not be
    /// taken: the call is a new one, and the snapshot may not be the
    /// predicate any more (<see cref="StaleSnapshotReached"/>).</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public bool SelfTailSafePoint(int functorId)
    {
        Diagnostics.AreaTrace.Note(CellsAllocated, _stackTop, _b, _heapTop);
        if (_heapTop < _safePointLimit) return false;
        SafePointDueAtCall(functorId);
        return _staleSnapshotReached;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void SafePointDueRechecking()
    {
        RecheckStaleSnapshot();
        SafePointDue();
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void SafePointDueAtCallRechecking(int functorId)
    {
        RecheckStaleSnapshot();
        SafePointDueAtCall(functorId);
    }

    // ADR-023. Never under a snapshot's method: running, it is named nowhere
    // the engine's walk looks, and would be taken for unused.
    private void RecheckStaleSnapshot()
    {
        if (_staleSnapshotReached && ++_staleSnapshotVisits >= _staleSnapshotRecheckAfter)
        {
            _staleSnapshotVisits = 0;
            StaleSnapshotRecheck?.Invoke(this);
            if (_staleSnapshotReached && _staleSnapshotRecheckAfter < StaleSnapshotRecheckLast)
                _staleSnapshotRecheckAfter *= 2;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void SafePointDueAtDispatch(int target)
    {
        RecheckStaleSnapshot();
        if (!SafePointPending()) return;
        try
        {
            if (IsResumeMarker(target))
                MaybeCollectHeapSlowAtCall(DecodeResumeMarker(target).FunctorId);
            else
                MaybeCollectHeapSlow();
        }
        finally { RearmSafePointLimit(); }
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void SafePointDueAtReturn()
    {
        if (!SafePointPending()) return;
        try { MaybeCollectHeapSlowBounded(0); }
        finally { RearmSafePointLimit(); }
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void MaybeCollectHeapSlowAtCall(int functorId)
        => MaybeCollectHeapSlowBounded(FunctorTable.Lookup(functorId).Arity);

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void MaybeCollectHeapSlowBounded(int liveRegisters)
    {
        if (!GcPreciseRegisterBounds) liveRegisters = -1;
        _gcLiveRegisterBound = liveRegisters;
        try { MaybeCollectHeapSlow(); }
        finally { _gcLiveRegisterBound = -1; }
    }

    /// <summary>Explicit collection with a known live-register bound —
    /// <c>garbage_collect/0</c> (arity 0: nothing is live in the bank).</summary>
    public int CollectHeapBounded(int liveRegisters)
    {
        _gcLiveRegisterBound = liveRegisters;
        try { return CollectHeap(); }
        finally { _gcLiveRegisterBound = -1; }
    }

    // Requests from other threads, one bit each, read at every safe point. One
    // field, so every safe point pays one read whatever is asked of it.
    private const int SafePointDebugArm = 1, SafePointAtomMark = 2, SafePointRelease = 4;
    private volatile int _safePointRequests;
    // ADR-035 D5+ — the pending arm, set from the session's watcher thread.
    private System.Action<Activation>? _debugArmAction;

    /// <summary>Asks this activation to run <paramref name="arm"/> on its own thread at
    /// the next safe point — the one sound way a watcher thread turns full debug on for
    /// a machine that is mid-run. Harmless on an activation that already finished: the
    /// flag is simply never consumed.</summary>
    public void RequestDebugArm(System.Action<Activation> arm)
    {
        _debugArmAction = arm;
        SetSafePointRequest(SafePointDebugArm);
    }

    private void SetSafePointRequest(int request)
    {
        int seen;
        do seen = _safePointRequests;
        while (Interlocked.CompareExchange(ref _safePointRequests, seen | request, seen) != seen);
        _safePointLimit = 0;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void ApplySafePointRequests()
    {
        int requests = Interlocked.Exchange(ref _safePointRequests, 0);
        if ((requests & SafePointDebugArm) != 0)
        {
            var arm = _debugArmAction;
            _debugArmAction = null;
            arm?.Invoke(this);
        }
        if ((requests & SafePointAtomMark) != 0) ServeAtomMarkRequest(heapCollectionFollows: true);
        if ((requests & SafePointRelease) != 0) _releaseDue = true;
    }

    // At a backtrack safe point only the atom mark is served: a debug arm waits
    // for a goal boundary.
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void TakeAtomMarkRequest()
    {
        int seen;
        do seen = _safePointRequests;
        while (Interlocked.CompareExchange(ref _safePointRequests, seen & ~SafePointAtomMark, seen) != seen);
        ServeAtomMarkRequest(heapCollectionFollows: false);
    }

    // Not NoInlining: see ThrowNoEnv.
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowQueryCancelled()
        => throw new OperationCanceledException("Prolog query cancelled at a safe point.");

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void MaybeCollectHeapSlow()
    {
        if (_gcOnlyAt >= 0)
        {
            _gcSafePointCount++;
            if (_gcSafePointCount == _gcOnlyAt) CollectHeap();
            return;
        }
        if (_gcUpTo >= 0)
        {
            _gcSafePointCount++;
            if (_gcSafePointCount <= _gcUpTo) CollectHeap();
            return;
        }
        if (_gcStressMode)
        {
            _gcSafePointCount++;
            CollectHeap();
            return;
        }
        if (_gcThreshold <= 0 || _heapTop < _gcThreshold) return;
        // Watermark crossed: collect, then re-arm from the log of the last
        // collections (HeapGcPolicy).
        long before = _heapTop;
        long roots = (long)_stackTop + _bindingTrailTop + _extraTrailTop;
        int runs = HeapGcRuns;
        CollectHeap();
        int floor = _config.GcThreshold > 0 ? _config.GcThreshold : (1 << 18);
        // Inhibited: the limit stays, so the first safe point after the region
        // collects. Moved past the heap, a loop whose crossings all fall in a
        // region would never collect.
        if (HeapGcRuns == runs) return;
        _gcLog ??= new HeapGcPolicy.Entry[HeapGcPolicy.LogSize];
        var last = new HeapGcPolicy.Entry(before, _heapTop, roots, 0);
        HeapGcPolicy.Entry? previous = _gcLogCount > 0
            ? _gcLog[(_gcLogCount - 1) % HeapGcPolicy.LogSize] : null;
        long margin = HeapGcPolicy.Margin(last, previous, floor);
        long next = HeapGcPolicy.NextThreshold(_heapTop, margin, HeapCeiling());
        next = System.Math.Min(next, HeapGcPolicy.ArrayLimit(_heapTop, _heap.Length, floor));
        _gcLog[_gcLogCount++ % HeapGcPolicy.LogSize] = last with { Margin = next - _heapTop };
        _gcThreshold = next > int.MaxValue ? int.MaxValue : (int)next;
        if (_releaseDue) ReleaseUnused();
    }

    // ADR-016's adaptive trigger: the last collections, oldest first once the
    // ring wraps, and the heap's ceiling in cells, taken at the first
    // collection.
    private HeapGcPolicy.Entry[]? _gcLog;
    private int _gcLogCount;
    private long _gcCeiling;

    /// <summary>The collections the trigger remembers, oldest first. Tests.</summary>
    internal HeapGcPolicy.Entry[] GcLog()
    {
        int n = System.Math.Min(_gcLogCount, HeapGcPolicy.LogSize);
        var result = new HeapGcPolicy.Entry[n];
        for (int i = 0; i < n; i++)
            result[i] = _gcLog![(_gcLogCount - n + i) % HeapGcPolicy.LogSize];
        return result;
    }

    /// <summary>The heap top at which the next collection triggers. Tests.</summary>
    internal int GcThresholdCells => _gcThreshold;

    /// <summary>ADR-035 D5+ — how many collections have actually run (compacting the heap
    /// and rewriting the trail). The debugger's rewind history records this per mark: a
    /// mark taken before a collection indexes a heap and a trail that no longer exist,
    /// and matching the count is how such marks are recognised and refused.</summary>
    // Non-zero while a region is running that holds heap indices outside the
    // root set — the attribute wakeup drain. Raised/lowered in pairs.
    private int _gcInhibit;

    /// <summary>Suppresses collection while a half-built structure is held in
    /// C# locals. Nests; every raise must be paired with a lower.</summary>
    public void EnterGcInhibit() => _gcInhibit++;
    public void ExitGcInhibit() => _gcInhibit--;

    private System.Collections.Generic.List<(Cell[] Cells, int Count)>? _heldCells;

    /// <summary>Makes the first <paramref name="count"/> cells of an array of
    /// the caller's roots of the collector, which moves them in place, until the
    /// matching <see cref="ReleaseCells"/>. For a run of a goal in the middle of
    /// another: what the caller saved of the interrupted one. Nests.</summary>
    public void HoldCells(Cell[] cells, int count) => (_heldCells ??= new()).Add((cells, count));

    public void ReleaseCells() => _heldCells!.RemoveAt(_heldCells.Count - 1);

    private void MarkHeldCells()
    {
        if (_heapHolders is { } holders)
            foreach (var holder in holders) holder.MarkHeap(GcMarkCell, GcMarkReferents);
        if (_heldCells is null) return;
        foreach (var (cells, count) in _heldCells)
            for (int i = 0; i < count; i++) GcMarkReferents(cells[i]);
    }

    private void RelocateHeldCells(GcForwarding forward)
    {
        if (_heapHolders is { } holders)
            foreach (var holder in holders)
                holder.MoveHeap(i => RelocIndex(i, forward), c => RelocateCell(c, forward));
        if (_heldCells is null) return;
        foreach (var (cells, count) in _heldCells)
            for (int i = 0; i < count; i++) cells[i] = RelocateCell(cells[i], forward);
    }

    private System.Collections.Generic.List<IHeapHolder>? _heapHolders;

    /// <summary>Makes what <paramref name="holder"/> keeps roots of the
    /// collector until the matching <see cref="ReleaseHeap"/>: for a walk of a
    /// term that runs a goal in the middle. It costs nothing until a
    /// collection. Nests.</summary>
    public void HoldHeap(IHeapHolder holder) => (_heapHolders ??= new()).Add(holder);

    public void ReleaseHeap() => _heapHolders!.RemoveAt(_heapHolders.Count - 1);

    public int HeapGcCount { get; private set; }

    /// <summary>How many times the collector ran, whether or not it found
    /// anything to move. The two numbers differ by the collections that marked
    /// the whole heap live and returned without compacting, and telling them
    /// apart is the difference between "the collector never engaged" and "it
    /// engaged and there was nothing to give back" — which
    /// <c>statistics/0</c> reported as the same thing, `0 collections`, on a
    /// query whose memory came back through backtracking rather than through
    /// the collector.</summary>
    public int HeapGcRuns { get; private set; }

    /// <summary>Cells reclaimed across every collection of this activation —
    /// the companion of <see cref="HeapGcCount"/> for statistics/0.</summary>
    public long HeapGcReclaimedCells { get; private set; }

    /// <summary>Cells the most recent collection of this activation reclaimed,
    /// 0 for one that found the whole heap live.</summary>
    public long HeapGcLastReclaimedCells { get; private set; }

    /// <summary>Runs a mark-compact collection of the heap. Returns the
    /// number of cells reclaimed (0 if the collector bailed). Safe to
    /// call only at a safe point — between WAM instructions — where the
    /// machine state is consistent (no half-built structure).</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.Fixed)]
    public int CollectHeap()
    {
        // The collector used to bail here whenever an attributed variable or a
        // setup_call_cleanup handler was live, which meant a single dif/2
        // turned it off for the rest of the query. Those structures hold heap
        // indices the heap walk does not reach, so they are marked and
        // relocated explicitly — see MarkExternalHolders /
        // RelocateExternalHolders.
        //
        // What that bail also did, without saying so, was make the wakeup drain
        // atomic with respect to collection: it builds a verify_attributes goal
        // from heap indices held in C# locals and then meta-calls it, and a
        // collection in the middle leaves those locals naming moved cells. That
        // is what GcInhibit protects now — a bounded region rather than the
        // rest of the query.
        if (_gcInhibit > 0) return 0;

        int oldTop = _heapTop;
        if (oldTop == 0) return 0;
        HeapGcRuns++;
        HeapGcLastReclaimedCells = 0;
        // Before the mark: what an entry of no use holds is garbage.
        if (_extraTrailTop > 1 || _trailEverything) CompactTrailsWhole();

        // ---- mark every cell reachable from the roots. ----
        ulong[] bits = GcMarkBits(oldTop);
        if (_gcWork is null || _gcWork.Length < 1024) _gcWork = new int[1024];
        // the mark primitives are private methods over these
        // fields (direct calls from MarkRoots / the trace loop); delegates
        // remain only for the external OnGcMark hook.
        _gcWorkTop = 0;
        _gcOldTop = oldTop;
        ResetSideTableLiveSets();
        // ADR-003: past the atom threshold this trace marks the atoms too.
        long atomEpoch = BeginCollectionAtomMark();

        MarkRoots(oldTop);
        // The attribute trail log, the wakeup queue and the cleanup handlers
        // hold heap indices the heap walk does not reach, so they are roots.
        // The attribute table is not one of them (ADR-052): its rows are
        // reached through their own live variables and swept when they are
        // not. Marking these is the half of "collect with attvars live" that
        // is purely additive; relocating them is the other half.
        MarkExternalHolders(oldTop);
        // Pending b_setval restores hold old-value cells (possibly compounds).
        MarkExternalTrailRoots(GcMarkReferents);
        OnGcMark?.Invoke(GcMarkCell, GcMarkReferents);

        // Trace to fixpoint. (_gcWork can be resized by GcMarkCell, so
        // re-read the field each iteration.)
        while (_gcWorkTop > 0)
            GcMarkReferents(_heap[_gcWork[--_gcWorkTop]]);

        // ADR-052: the trace has now decided which attributed variables are
        // reachable, so the rows of the ones that are not are garbage. They
        // must go before relocation: a dead home relocates to wherever the
        // next live cell landed, and the row would come to answer for an
        // unrelated variable. Dropping them also stops the table itself
        // from growing without bound, which freeing their cells does not.
        AttrSweepUnmarked(bits, oldTop);

        // ADR-053: and the same for the side tables, off the ids the trace
        // recorded. Before relocation for the same reason -- though the ids
        // do not move, the AttrSnapshot relocation below walks the foreign
        // table and should not be handed entries the collector disproved.
        ForeignSweepUnmarked(_gcForeignLive);
        NumericSweepUnmarked(_gcRationalLive);
        EndCollectionAtomMark(atomEpoch);

        // ---- forwarding addresses (order-preserving slide): the count of
        // marked cells before each 64-cell word, one pass over the words; a
        // cell's new address is its word's count plus a popcount inside the
        // word (GcForwarding.Of), the top's the new live count. ----
        int words = (oldTop >> 6) + 1;
        int[] prefix = _gcPrefix is { } pf && pf.Length > words ? pf : (_gcPrefix = new int[words + (words >> 2) + 16]);
        int live = 0;
        for (int w = 0; w < words; w++)
        {
            prefix[w] = live;
            live += System.Numerics.BitOperations.PopCount(bits[w]);
        }
        prefix[words] = live;
        var forward = new GcForwarding(bits, prefix, oldTop);

        if (live == oldTop) return 0;   // nothing to reclaim (and nothing moved:
                                        // debugger marks etc. stay valid as they are,
                                        // which is why HeapGcCount bumps only below)
        HeapGcCount++;
        HeapGcReclaimedCells += oldTop - live;
        HeapGcLastReclaimedCells = oldTop - live;

        // ---- rewrite payloads and slide the live cells left, one pass over
        // the set bits. A cell's destination is the count of live cells
        // before it, never past its own index and already vacated: the live
        // cells before it have moved, and a dead one is free. ----
        int dest = 0;
        for (int w = 0; w < words; w++)
        {
            ulong word = bits[w];
            while (word != 0)
            {
                int i = (w << 6) + System.Numerics.BitOperations.TrailingZeroCount(word);
                word &= word - 1;
                _heap[dest++] = RelocateCell(_heap[i], forward);
            }
        }

        // ---- relocate every external holder of a heap index. ----
        RelocateRoots(forward, oldTop);
        RelocateExternalHolders(forward, oldTop);
        RelocateExternalTrail(c => RelocateCell(c, forward));
        OnGcRelocate?.Invoke(
            idx => RelocIndex(idx, forward),
            c => RelocateCell(c, forward),
            p => RelocBoundary(p, forward));

        _cellsReclaimed += oldTop - live;
        _heapTop = live;
        _hb = RelocBoundary(_hb, forward);

        return oldTop - live;
    }

    /// <summary>Marks the roots that live outside the heap-root set. Each of
    /// these is a structure the collector does not otherwise walk but which
    /// holds heap indices, so a cell reachable only from one of them would be
    /// freed under a live reference.
    ///
    /// <para>The attribute trail log is the subtle one: it holds an attribute's
    /// previous value so backtracking can restore it. Nothing else need
    /// reference that term — the current value replaced it — so without this it
    /// is collected and backtracking restores a dangling index.</para>
    ///
    /// <para>The attribute table is deliberately absent (ADR-052). A row is
    /// not a reason to keep its variable: it is reached through the variable
    /// (GcMarkReferents' AttVar case), never the other way round, and the
    /// rows the trace disproves are swept before relocation.</para></summary>
    private void MarkExternalHolders(int oldTop)
    {
        foreach (var (home, _, oldValue) in _attrTrailLog)
        {
            if (home == int.MinValue) continue;   // dead record (cut-dropped entry)
            if ((uint)home < (uint)oldTop) GcMarkCell(home);
            if ((uint)oldValue < (uint)oldTop) GcMarkCell(oldValue);
        }
        for (int wi = 0; wi < _pendingWakeups.Count; wi++)
        {
            var (_, attrValueIdx, otherIdx, attvarHome) = _pendingWakeups[wi];
            if ((uint)attrValueIdx < (uint)oldTop) GcMarkCell(attrValueIdx);
            if ((uint)otherIdx < (uint)oldTop) GcMarkCell(otherIdx);
            if ((uint)attvarHome < (uint)oldTop) GcMarkCell(attvarHome);
        }
        MarkCleanupRoots();
        MarkHeldCells();
    }

    /// <summary>Relocates every external holder's heap indices. Runs in the
    /// same pass as the rest of the relocation: compaction reuses addresses, so
    /// an index left unmapped can come to name an unrelated cell.</summary>
    private void RelocateExternalHolders(GcForwarding forward, int oldTop)
    {
        // The attribute table is rebuilt: its keys are heap indices, so this is
        // a re-key, not an in-place edit.
        AttrRekeyAll(idx => RelocIndex(idx, forward));

        for (int i = 0; i < _attrTrailLog.Count; i++)
        {
            var (home, module, oldValue) = _attrTrailLog[i];
            int moved = RelocIndex(home, forward);
            _attrTrailLog[i] = (moved, module,
                                oldValue < 0 ? oldValue : RelocIndex(oldValue, forward));
            AttrLogMirrorSet(i, moved);
        }

        for (int i = 0; i < _pendingWakeups.Count; i++)
        {
            var (module, attrValueIdx, otherIdx, attvarHome) = _pendingWakeups[i];
            _pendingWakeups[i] = (module,
                RelocIndex(attrValueIdx, forward),
                RelocIndex(otherIdx, forward),
                RelocIndex(attvarHome, forward));
        }

        RelocateCleanupRoots(c => RelocateCell(c, forward));
        RelocateHeldCells(forward);

        // call_residue_vars snapshots observe by raw address and deliberately
        // do not retain, so they are relocated but never marked.
        //
        // ADR-052: which makes a dead home the hazard AttrSnapshot's own
        // comment warns about -- RelocIndex on an unmarked index yields
        // where the next live cell landed, so the entry would come to name
        // an unrelated variable and '$attv_new_since' would read a
        // genuinely new attributed variable as already-seen. An entry the
        // collector did not mark is dropped instead of mapped.
        foreach (object? o in _foreignTable)
            if (o is AttrSnapshot snap)
            {
                var mapped = new System.Collections.Generic.HashSet<int>(snap.Homes.Count);
                foreach (int home in snap.Homes)
                {
                    if ((uint)home < (uint)oldTop && !forward.Marked(home))
                        continue;                       // died in this collection
                    mapped.Add(RelocIndex(home, forward));
                }
                snap.Homes.Clear();
                foreach (int home in mapped) snap.Homes.Add(home);
            }
    }


    /// <summary>Temporary probe — how many cells are reachable right now.
    /// Runs the mark phase and reports; moves nothing.</summary>
    public (int Live, int Total) HeapLiveProbe()
    {
        int oldTop = _heapTop;
        if (oldTop == 0) return (0, 0);
        GcMarkBits(oldTop);
        if (_gcWork is null || _gcWork.Length < 1024) _gcWork = new int[1024];
        _gcWorkTop = 0;
        _gcOldTop = oldTop;
        MarkRoots(oldTop);
        MarkExternalHolders(oldTop);
        MarkExternalTrailRoots(GcMarkReferents);
        OnGcMark?.Invoke(GcMarkCell, GcMarkReferents);
        while (_gcWorkTop > 0)
            GcMarkReferents(_heap[_gcWork[--_gcWorkTop]]);
        return (GcCountMarked(_gcBits!, oldTop), oldTop);
    }

    /// <summary>Diagnostic (the stack-roots GC arc): attributes retained heap
    /// cells to individual roots. Marks from every root except the register
    /// bank and the control stack first (the baseline), then feeds registers
    /// and stack slots one at a time, charging each the cells only it newly
    /// reaches (order-dependent: an earlier slot absorbs shared structure —
    /// good enough to name the offenders). Stack slots are classified by
    /// walking the live frame/CP chains: Y-slot i of the frame at base b
    /// (with its recorded live count), CP argument, control word, or
    /// unattributed. Prints the top offenders to stderr; moves nothing.</summary>
    public void HeapRootAttributionProbe(int top = 25)
    {
        int oldTop = _heapTop;
        if (oldTop == 0) return;
        GcMarkBits(oldTop);
        if (_gcWork is null || _gcWork.Length < 1024) _gcWork = new int[1024];
        _gcWorkTop = 0;
        _gcOldTop = oldTop;
        _gcMarkCount = 0;

        void Drain()
        {
            while (_gcWorkTop > 0)
                GcMarkReferents(_heap[_gcWork[--_gcWorkTop]]);
        }

        // Baseline: everything except registers + control stack, each
        // category charged separately.
        int c0 = _gcMarkCount;
        for (int k = 0; k < _bindingTrailTop; k++) GcMarkCell(_bindingTrail[k]);
        Drain();
        int cBind = _gcMarkCount - c0; c0 = _gcMarkCount;
        for (int k = 0; k < _extraTrailTop; k++)
        {
            var e = _extraTrail[k];
            if (e.Type == TrailType.ValueChange)
            {
                GcMarkCell(e.HeapIdx);
                GcMarkReferents(e.OldValue);
            }
        }
        Drain();
        int cExtra = _gcMarkCount - c0; c0 = _gcMarkCount;
        for (int i = 0; i < _catchFrames.Count; i++)
        {
            GcMarkCell(_catchFrames[i].CatcherHeapIdx);
            GcMarkCell(_catchFrames[i].RecoveryHeapIdx);
        }
        Drain();
        int cCatch = _gcMarkCount - c0; c0 = _gcMarkCount;
        int h0 = _gcMarkCount;
        // ADR-052: the table is not a root. It is charged nothing here on
        // purpose -- a breakdown that marked it would over-report against
        // the collection it is meant to explain. An attribute term reached
        // through its live variable is charged to whatever root reached the
        // variable, which is the honest attribution.
        int hTable = 0;
        foreach (var (home, _, oldValue) in _attrTrailLog)
        {
            if (home == int.MinValue) continue;   // dead record
            if ((uint)home < (uint)oldTop) GcMarkCell(home);
            if ((uint)oldValue < (uint)oldTop) GcMarkCell(oldValue);
        }
        Drain();
        int hLog = _gcMarkCount - h0; h0 = _gcMarkCount;
        for (int wi = 0; wi < _pendingWakeups.Count; wi++)
        {
            var (_, attrValueIdx, otherIdx, attvarHome) = _pendingWakeups[wi];
            if ((uint)attrValueIdx < (uint)oldTop) GcMarkCell(attrValueIdx);
            if ((uint)otherIdx < (uint)oldTop) GcMarkCell(otherIdx);
            if ((uint)attvarHome < (uint)oldTop) GcMarkCell(attvarHome);
        }
        Drain();
        int hWake = _gcMarkCount - h0; h0 = _gcMarkCount;
        MarkCleanupRoots();
        MarkHeldCells();
        Drain();
        int hClean = _gcMarkCount - h0;
        int cHolders = _gcMarkCount - c0; c0 = _gcMarkCount;
        System.Console.Error.WriteLine(
            $"[gc-roots] holders breakdown: attrTable={hTable} (n={AttrRecordTotal})"
            + $" attrTrailLog={hLog} (n={_attrTrailLog.Count}) wakeups={hWake} (n={_pendingWakeups.Count})"
            + $" cleanups={hClean}");
        MarkExternalTrailRoots(GcMarkReferents);
        Drain();
        int cExtTrail = _gcMarkCount - c0; c0 = _gcMarkCount;
        OnGcMark?.Invoke(GcMarkCell, GcMarkReferents);
        Drain();
        int cHook = _gcMarkCount - c0;
        int baseline = _gcMarkCount;
        System.Console.Error.WriteLine(
            $"[gc-roots] baseline breakdown: bindingTrail={cBind} (entries={_bindingTrailTop})"
            + $" extraTrail={cExtra} (entries={_extraTrailTop}) catchFrames={cCatch} (n={_catchFrames.Count})"
            + $" externalHolders={cHolders} externalTrail={cExtTrail} markHook={cHook}");

        var offenders = new List<(string Kind, int Index, Cell Cell, int Retained)>();
        for (int i = 0; i < _registers.Length; i++)
        {
            int before = _gcMarkCount;
            GcMarkReferents(_registers[i]);
            Drain();
            if (_gcMarkCount > before)
                offenders.Add(("X", i, _registers[i], _gcMarkCount - before));
        }
        for (int i = 0; i < _stackTop; i++)
        {
            int before = _gcMarkCount;
            GcMarkReferents(_stack[i]);
            Drain();
            if (_gcMarkCount > before)
                offenders.Add(("stack", i, _stack[i], _gcMarkCount - before));
        }

        // Frame/CP attribution maps for the stack offenders.
        var frameOfSlot = new Dictionary<int, string>();
        void MapFrame(int e)
        {
            while (e >= 0 && e + EnvY1Offset <= _stackTop)
            {
                int n = (int)_stack[e + EnvNOffset].Data;
                frameOfSlot.TryAdd(e + EnvCeOffset, $"frame@{e}.CE");
                frameOfSlot.TryAdd(e + EnvCpOffset, $"frame@{e}.CP");
                frameOfSlot.TryAdd(e + EnvNOffset, $"frame@{e}.N");
                int maxY = _stackTop - e - EnvY1Offset;
                for (int y = 0; y < System.Math.Min(n < 0 ? 0 : n, maxY); y++)
                    frameOfSlot.TryAdd(e + EnvY1Offset + y, $"frame@{e}.Y{y}(live,N={n})");
                int parent = (int)_stack[e + EnvCeOffset].Data;
                if (parent == e) break;
                e = parent;
            }
        }
        int chainLen = 0, lowestE = _e;
        for (int e2 = _e; e2 >= 0 && e2 + EnvY1Offset <= _stackTop && chainLen < 1_000_000; )
        {
            chainLen++; lowestE = e2;
            int p2 = (int)_stack[e2 + EnvCeOffset].Data;
            if (p2 == e2) break;
            e2 = p2;
        }
        System.Console.Error.WriteLine(
            $"[gc-roots] E-chain: frames={chainLen} lowest={lowestE}");
        MapFrame(_e);
        int b = _b, guard = 0;
        while (b >= 0 && b < _stackTop && guard++ < 100000)
        {
            int ar = (int)_stack[b + CpArityOffset].Data;
            if (ar < 0 || ar > 4096 || b + CpSize(ar) > _stackTop) break;
            for (int i = 0; i < ar; i++)
                frameOfSlot.TryAdd(b + CpArg1Offset + i, $"cp@{b}.A{i}");
            MapFrame((int)_stack[b + CpCeOffset(ar)].Data);
            int pv = (int)_stack[b + CpBOffset(ar)].Data;
            if (pv == b) break;
            b = pv;
        }

        offenders.Sort((x, y) => y.Retained.CompareTo(x.Retained));
        System.Console.Error.WriteLine(
            $"[gc-roots] heapTop={oldTop} baseline(non-stack)={baseline} "
            + $"total-live={_gcMarkCount} stackTop={_stackTop} E={_e} B={_b}");
        int shown = 0;
        foreach (var (kind, idx, cell, retained) in offenders)
        {
            if (shown++ >= top) break;
            string attr = kind == "stack" && frameOfSlot.TryGetValue(idx, out string? f)
                ? f : (kind == "stack" ? "UNATTRIBUTED" : "");
            System.Console.Error.WriteLine(
                $"[gc-roots]   {kind}[{idx}] {cell.Tag}->{(cell.Tag is Tag.Ref or Tag.Str or Tag.Lis or Tag.AttVar or Tag.Pstr ? cell.AsHeapIndex : 0)} retains={retained} {attr}");
        }
    }

    /// <summary>Returns <paramref name="c"/> with its heap-index payload
    /// (if any) mapped through <paramref name="forward"/>. Atomic cells
    /// are returned unchanged.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.Fixed)]
    private static Cell RelocateCell(Cell c, in GcForwarding forward)
    {
        // A valid heap index is in [0, oldTop).
        int oldTop = forward.OldTop;
        switch (c.Tag)
        {
            case Tag.Ref:
                return InBounds(c.AsHeapIndex, oldTop) ? Cell.Ref(forward.Of(c.AsHeapIndex)) : c;
            case Tag.Str:
                return InBounds(c.AsHeapIndex, oldTop) ? Cell.Str(forward.Of(c.AsHeapIndex)) : c;
            case Tag.Lis:
                return InBounds(c.AsHeapIndex, oldTop) ? Cell.Lis(forward.Of(c.AsHeapIndex)) : c;
            case Tag.AttVar:
                return InBounds(c.AsHeapIndex, oldTop) ? Cell.AttVar(forward.Of(c.AsHeapIndex)) : c;
            case Tag.BigInt:
                // ADR-064: the payload is the heap index of the block's header.
                return InBounds(c.AsHeapIndex, oldTop) ? Cell.BigInt(forward.Of(c.AsHeapIndex)) : c;
            case Tag.Float:
                // Preserve tag + the 4 high mantissa/exponent bits (payload
                // bits 56..59); rewrite only the low-32-bit paired index.
                return InBounds(c.FloatPairedIndex, oldTop)
                    ? new Cell((c.Data & unchecked((long)0xFFFFFFFF00000000L))
                               | (uint)forward.Of(c.FloatPairedIndex))
                    : c;
            case Tag.Pstr:
                return InBounds(c.AsPstrBufferIndex, oldTop)
                    ? Cell.Pstr(c.AsPstrLength, forward.Of(c.AsPstrBufferIndex), c.AsPstrOffset, c.AsPstrKind, c.AsPstrIsAstral)
                    : c;
            default:
                return c;   // atomic / leaf
        }
    }

    private static bool InBounds(int idx, int oldTop) => (uint)idx < (uint)oldTop;

    // de-closured mark/enqueue (was a closure local invoked
    // through Action<int>). Guards bounds defensively — a root should
    // never reference outside [0, _gcOldTop), but a stray value must not
    // crash the collector.
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    private void GcMarkCell(int addr)
    {
        ulong[] bits = _gcBits!;
        if ((uint)addr >= (uint)_gcOldTop) return;
        int w = addr >> 6;
        ulong bit = 1UL << (addr & 63);
        if ((bits[w] & bit) != 0) return;
        bits[w] |= bit;
        _gcMarkCount++;
        int[] work = _gcWork!;
        if (_gcWorkTop == work.Length)
        {
            System.Array.Resize(ref work, work.Length * 2);
            _gcWork = work;
        }
        work[_gcWorkTop++] = addr;
    }

    // de-closured referent enqueue (was a closure local invoked
    // through Action<Cell>). Enqueues the cells a value cell references
    // (without marking the value cell itself — used both for heap cells
    // during the trace and for root cells that live off-heap in registers /
    // Y slots). The whole stack is scanned conservatively (see MarkRoots),
    // so a value cell can be a genuine live reference or a stale leftover in
    // a dead slot. Every payload is bounds-guarded, and a Str is only
    // followed when its target really is a Functor cell — a stale Str
    // pointing at a non-functor (or out of range) is left as a leaf
    // rather than chasing garbage into FunctorTable. Control words are
    // never seen here: they are Tag.RawInt, which falls through to the
    // leaf default. The worst a stale-but-plausible ref can do is
    // over-retain (keep a still-addressable cell alive) — never crash
    // and never corrupt.
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.Fixed)]
    private void GcMarkReferents(Cell c)
    {
        int oldTop = _gcOldTop;
        switch (c.Tag)
        {
            case Tag.Ref:
                GcMarkCell(c.AsHeapIndex);
                break;
            case Tag.AttVar:
                GcMarkCell(c.AsHeapIndex);
                // ADR-052: reaching an attributed variable reaches its
                // attributes, and this is the only way a row is reached --
                // the table itself is not a root. Costs nothing for a cell
                // that is not an attributed variable, which is the reason
                // the edge lives here and not in GcMarkCell.
                //
                // A conservatively-scanned slot holding a stale cell that
                // reads as AttVar probes a home that may no longer be that
                // variable's: over-retention, never a wrong answer, exactly
                // as the note above this method describes for every other
                // stale-but-plausible payload.
                AttrMarkValuesOf(c.AsHeapIndex);
                break;
            case Tag.Str:
            {
                int f = c.AsHeapIndex;
                if ((uint)f >= (uint)oldTop || _heap[f].Tag != Tag.Functor) break;
                GcMarkCell(f);
                var (_, arity) = FunctorTable.Lookup(_heap[f].AsFunctorId);
                for (int i = 1; i <= arity && f + i < oldTop; i++) GcMarkCell(f + i);
                break;
            }
            case Tag.Lis:
            {
                int h = c.AsHeapIndex;
                if ((uint)(h + 1) >= (uint)oldTop) break;
                GcMarkCell(h);
                GcMarkCell(h + 1);
                break;
            }
            case Tag.Float:
                GcMarkCell(c.FloatPairedIndex);
                break;
            case Tag.BigInt:
            {
                // ADR-064: the header and its limbs, all RawInt leaves, are
                // reached only through cells like this one. Bounds-guarded
                // like the PSTR arm: a stale slot can read as a BigInt whose
                // index lands on anything, and the worst allowed outcome is
                // over-retention.
                int h = c.AsHeapIndex;
                if ((uint)h >= (uint)oldTop || _heap[h].Tag != Tag.RawInt) break;
                int n = Limbs.Count(_heap[h]);
                if (n <= 0 || (uint)(h + n) >= (uint)oldTop) break;
                for (int i = 0; i <= n; i++) GcMarkCell(h + i);
                break;
            }
            case Tag.Rational:
                if (_gcRationalLive is { } rt
                    && (uint)c.AsRationalId < (uint)rt.Length)
                    rt[c.AsRationalId] = true;
                break;
            case Tag.Foreign:
                // ADR-053: the one place a foreign cell is ever looked
                // at. Recording the id here is what makes the foreign
                // table a weak holder: an entry the trace never reaches
                // is released by the sweep. Costs nothing for any other
                // tag, which is why the edge lives here.
                //
                // Bounds-guarded like every other payload: the stack is
                // scanned conservatively, so a stale slot can read as
                // Foreign with an id past the table. Ignoring that is
                // the safe direction -- it can only over-retain.
                if (_gcForeignLive is { } fgn
                    && (uint)c.AsForeignId < (uint)fgn.Length)
                    fgn[c.AsForeignId] = true;
                break;
            case Tag.Atom:
                _atomMarkSet?.Add(c.AsAtomId);
                break;
            case Tag.Functor:
                _atomMarkSet?.AddFunctor(c.AsFunctorId);
                break;
            case Tag.Pstr:
            {
                int bufStart = c.AsPstrBufferIndex;
                int bufCount = (c.AsPstrOffset + c.AsPstrLength
                                + Cell.PstrCodeUnitsPerBuffer - 1)
                               / Cell.PstrCodeUnitsPerBuffer;
                if ((uint)(bufStart + bufCount) >= (uint)oldTop) break;
                for (int i = 0; i < bufCount; i++) GcMarkCell(bufStart + i);
                GcMarkCell(bufStart + bufCount);   // logical tail cell
                break;
            }
            // Int, PstrBuffer, RawInt (control words, big-integer headers and
            // limbs): leaves. An atom and a functor's name are recorded only
            // while an atom mark runs (ADR-003).
        }
    }

    // Relocate a bare heap-address root, leaving an out-of-range index
    // (a transient/dead slot, never a live heap cell) untouched.
    private static int RelocIndex(int idx, in GcForwarding forward)
        => (uint)idx < (uint)forward.OldTop ? forward.Of(idx) : idx;

    // Relocate a heap-TOP boundary (valid range [0, oldTop], inclusive —
    // forward[oldTop] is the new live count). A stale/garbage boundary
    // outside that range is left untouched rather than crashing.
    private static int RelocBoundary(int p, in GcForwarding forward)
        => (uint)p <= (uint)forward.OldTop ? forward.Of(p) : p;

    /// <summary>Marks the cells reachable from every root. The X register
    /// bank and the entire control stack are scanned <i>conservatively</i>:
    /// every slot in [0, _stackTop) is fed to <see cref="MarkReferents"/>.
    /// This is both safe and complete because control words (CE, CP, B, BP,
    /// arity, trail tops, HeapTop, Hb, ViewGen, B0, perm-count) are stored
    /// as <see cref="Tag.RawInt"/> cells — never <see cref="Tag.Ref"/> — so
    /// MarkReferents treats them as leaves, while every genuine heap
    /// reference (in a register, a frame Y-slot, or a CP saved argument) is
    /// a real tagged cell that gets marked regardless of which frame owns
    /// it. A stale reference in a dead slot can only over-retain a still-
    /// valid cell, never corrupt — and never crashes, thanks to the
    /// bounds + Str-functor guards in GcMarkReferents. This avoids the
    /// fragile precise frame-liveness walk, which under-counted roots in
    /// the tabling fixpoint's reused stack. Trails and catch frames carry
    /// bare heap indices, so they are marked explicitly. calls
    /// the de-closured <see cref="GcMarkReferents"/> /
    /// <see cref="GcMarkCell"/> directly — no per-slot delegate invoke.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.Fixed)]
    private void MarkRoots(int oldTop)
    {
        // X registers. With a live bound (a call boundary whose callee arity
        // is known) only the arguments are roots, and the dead registers are
        // cleared to a harmless leaf — a stale one would re-root its dead
        // structure at the next conservative collection, or dangle after
        // this one slides the heap. Without a bound: the whole bank,
        // conservatively.
        int liveRegs = _gcLiveRegisterBound;
        if (liveRegs >= 0)
        {
            for (int i = 0; i < liveRegs && i < _registers.Length; i++)
                GcMarkReferents(_registers[i]);
            for (int i = liveRegs; i < _registers.Length; i++)
                _registers[i] = Cell.Int(0);
        }
        else
        {
            for (int i = 0; i < _registers.Length; i++)
                GcMarkReferents(_registers[i]);
        }

        // Entire control stack — conservative. Control words are RawInt
        // (leaves); every real ref is marked no matter which frame it is in.
        //
        // The cost of that is retention: a slot a frame no longer reads still
        // roots whatever it holds, and last-call optimisation reuses frames
        // without clearing the slots above the live count. It is why a lazy
        // DCG holds every window it has consumed — the windows are dead but a
        // stale environment slot still names them. Making this precise needs a
        // per-frame live-slot count at the current continuation, which the
        // engine does not compute today.
        MarkStackRoots();

        // Binding trail: each entry is the heap address of a bound
        // variable that a backtrack will reset, so the cell must stay
        // valid (root) and the entry is relocated later.
        for (int k = 0; k < _bindingTrailTop; k++)
            GcMarkCell(_bindingTrail[k]);

        // Extra trail: ValueChange entries carry a heap address and an old
        // cell value that a backtrack restores; both are roots. The other
        // live types here (BigIntAlloc, CatchFrame) carry table/frame
        // indices, not heap addresses.
        for (int k = 0; k < _extraTrailTop; k++)
        {
            var e = _extraTrail[k];
            if (e.Type == TrailType.ValueChange)
            {
                GcMarkCell(e.HeapIdx);
                GcMarkReferents(e.OldValue);
            }
        }

        // Catch frames: the catcher and recovery terms are heap roots. Their
        // SnapE / RecoveryE environment chains need nothing here — the whole
        // control stack is scanned above — so only the heap terms are marked.
        for (int i = 0; i < _catchFrames.Count; i++)
        {
            CatchFrame cf = _catchFrames[i];
            GcMarkCell(cf.CatcherHeapIdx);
            GcMarkCell(cf.RecoveryHeapIdx);
        }
    }

    // Tags whose cells a root scan must look at; the rest (Int, RawInt control
    // words, PstrBuffer) are leaves. Atom and Functor join while an atom mark
    // runs.
    private const uint GcRootTags =
        (1u << (int)Tag.Ref) | (1u << (int)Tag.Str) | (1u << (int)Tag.Lis)
        | (1u << (int)Tag.Float) | (1u << (int)Tag.BigInt) | (1u << (int)Tag.Foreign)
        | (1u << (int)Tag.AttVar) | (1u << (int)Tag.Pstr) | (1u << (int)Tag.Rational);

    // Tags whose low 32 bits are a heap index: relocating one rewrites those
    // bits and keeps the tag (and Float's high payload bits), as RelocateCell
    // does. Pstr packs more than the index and goes through RelocateCell.
    private const uint GcIndexTags =
        (1u << (int)Tag.Ref) | (1u << (int)Tag.Str) | (1u << (int)Tag.Lis)
        | (1u << (int)Tag.Float) | (1u << (int)Tag.BigInt) | (1u << (int)Tag.AttVar);

    /// <summary>The control stack's part of <see cref="MarkRoots"/>: every
    /// slot, conservatively, as <see cref="GcMarkReferents"/> would see it.
    /// The stack is mostly control words and references to single cells, so
    /// leaves are skipped and a reference to a marked cell stops here.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.Fixed)]
    private void MarkStackRoots()
    {
        uint tags = GcRootTags;
        if (_atomMarkSet is not null) tags |= (1u << (int)Tag.Atom) | (1u << (int)Tag.Functor);
        Cell[] stack = _stack;
        ulong[] bits = _gcBits!;
        uint oldTop = (uint)_gcOldTop;
        int top = System.Math.Min(_stackTop, stack.Length);
        for (int i = 0; i < top; i++)
        {
            Cell c = stack[i];
            int tag = c.TagId;
            if ((tags & (1u << tag)) == 0) continue;
            if (tag == (int)Tag.Ref)
            {
                uint a = (uint)c.AsHeapIndex;
                if (a < oldTop && (bits[a >> 6] & (1UL << (int)(a & 63))) == 0)
                    GcMarkCell((int)a);
                continue;
            }
            GcMarkReferents(c);
        }
    }

    /// <summary>The control stack's part of <see cref="RelocateRoots"/>:
    /// every reference cell rewritten through the forwarding map, leaves
    /// untouched.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.Fixed)]
    private void RelocateStackRoots(in GcForwarding forward)
    {
        Cell[] stack = _stack;
        uint oldTop = (uint)forward.OldTop;
        int top = System.Math.Min(_stackTop, stack.Length);
        for (int i = 0; i < top; i++)
        {
            long data = stack[i].Data;
            int tag = (int)(data >> Cell.TagShift) & 0xF;
            if ((GcIndexTags & (1u << tag)) != 0)
            {
                uint idx = (uint)data;
                if (idx >= oldTop) continue;
                long keep = tag == (int)Tag.Float
                    ? data & unchecked((long)0xFFFFFFFF00000000L)
                    : (long)tag << Cell.TagShift;
                stack[i] = new Cell(keep | (uint)forward.Of((int)idx));
            }
            else if (tag == (int)Tag.Pstr)
                stack[i] = RelocateCell(stack[i], forward);
        }
    }

    /// <summary>Rewrites every external holder of a heap index through the
    /// forwarding map. The register bank and the whole control stack are
    /// relocated conservatively (matching <see cref="MarkRoots"/>):
    /// <see cref="RelocateCell"/> rewrites genuine reference cells and
    /// returns control words (<see cref="Tag.RawInt"/>) and other leaves
    /// unchanged. The one exception is each choice point's saved HeapTop /
    /// Hb, which are RawInt-tagged heap-top <i>boundaries</i> (not cell
    /// references) that must be mapped through <see cref="RelocBoundary"/>;
    /// the CP chain is walked separately to fix exactly those two slots per
    /// frame. Trails and catch frames hold bare indices, relocated
    /// explicitly.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.Fixed)]
    private void RelocateRoots(GcForwarding forward, int oldTop)
    {
        for (int i = 0; i < _registers.Length; i++)
            _registers[i] = RelocateCell(_registers[i], forward);

        // Whole control stack, conservatively: RawInt control words stay as
        // they are; every real reference cell (frame Y / CP arg) is relocated
        // in place.
        RelocateStackRoots(forward);

        // CP chain: the only stack slots needing boundary (not cell)
        // relocation are each frame's saved HeapTop / Hb. Re-write them as
        // RawInt so they retain the control-word tag.
        int b = _b;
        while (b >= 0 && b < _stackTop)
        {
            int arity = (int)_stack[b + CpArityOffset].Data;
            if (arity < 0 || arity > 4096 || b + CpSize(arity) > _stackTop) break;
            int htOff = b + CpHeapTopOffset(arity);
            _stack[htOff] = Cell.RawInt(RelocBoundary((int)_stack[htOff].Data, forward));
            int hbOff = b + CpHbOffset(arity);
            _stack[hbOff] = Cell.RawInt(RelocBoundary((int)_stack[hbOff].Data, forward));
            int prevB = (int)_stack[b + CpBOffset(arity)].Data;
            if (prevB == b) break;
            b = prevB;
        }

        for (int k = 0; k < _bindingTrailTop; k++)
            _bindingTrail[k] = RelocIndex(_bindingTrail[k], forward);

        for (int k = 0; k < _extraTrailTop; k++)
        {
            var e = _extraTrail[k];
            if (e.Type == TrailType.ValueChange)
            {
                e.HeapIdx = RelocIndex(e.HeapIdx, forward);
                e.OldValue = RelocateCell(e.OldValue, forward);
                _extraTrail[k] = e;
            }
        }

        for (int i = 0; i < _catchFrames.Count; i++)
        {
            CatchFrame cf = _catchFrames[i];
            cf.CatcherHeapIdx = RelocIndex(cf.CatcherHeapIdx, forward);
            cf.RecoveryHeapIdx = RelocIndex(cf.RecoveryHeapIdx, forward);
            cf.SnapHeapTop = RelocBoundary(cf.SnapHeapTop, forward);
            cf.SnapHb = RelocBoundary(cf.SnapHb, forward);
            _catchFrames[i] = cf;
        }
    }
}
