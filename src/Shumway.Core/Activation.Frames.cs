using System.ComponentModel;
using System.Numerics;

namespace Shumway.Core;

public sealed partial class Activation
{
    // ----- Activation registers (per ADR-005) -----
    // -1 means "none yet" for E, B, and B0. P and CP track the program counter and
    // continuation point; they are set when the interpreter is hooked up. B0 is
    // the value of B at the most recent procedure entry — neck_cut uses it as the
    // implicit cut barrier so the call protocol can distinguish CPs created inside
    // the current procedure from CPs that pre-existed it. _writeMode and
    // _unifyPointer track the read/write state set up by get_structure/get_list/
    // put_structure/put_list and stepped through by the unify_* family.
    [EditorBrowsable(EditorBrowsableState.Never)] public int _e = -1;
    [EditorBrowsable(EditorBrowsableState.Never)] public int _b = -1;
    [EditorBrowsable(EditorBrowsableState.Never)] public int _b0 = -1;
    private int _p = -1;
    [EditorBrowsable(EditorBrowsableState.Never)] public int _cp = -1;
    [EditorBrowsable(EditorBrowsableState.Never)] public bool _writeMode;
    [EditorBrowsable(EditorBrowsableState.Never)] public int _unifyPointer;

    // ADR-020 reserve-upfront write mode. When _reservedWrite is true the cells
    // at _unifyPointer are pre-allocated (by put_structure_r / put_list_r), so a
    // scalar unify_* writes in place (no AllocateHeap) and an auto-popping
    // write-pointer stack restores _unifyPointer to the parent after a nested
    // compound completes. Set only by the _r roots; cleared by the on-demand /
    // read entries and when the base frame pops. Ephemeral within one structure
    // build (no choice point spans it, so it is never trailed).
    [EditorBrowsable(EditorBrowsableState.Never)] public bool _reservedWrite;
    // Each frame: the parent-resume unify pointer (high 32) and the remaining
    // arg count (low 32), packed so the stack is one long[]. Depth = nesting
    // depth of the term being built; 32 is far beyond any real clause.
    private int[] _writeResume = new int[64];
    private int[] _writeRemaining = new int[64];
    private int _writeSp;

    public bool ReservedWrite => _reservedWrite;

    public Activation() : this(new ActivationConfig()) { }

    private static int _nextInstanceId;

    /// <summary>Identifies this activation among all of them. A query runs on
    /// its own activation, so anything holding a heap address from one can ask
    /// whether it is still looking at the heap it came from.</summary>
    public int InstanceId { get; } = System.Threading.Interlocked.Increment(ref _nextInstanceId);

    public Activation(ActivationConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        Validate(config);

        _config = config;
        _heap = new Cell[config.InitialHeapSize];
        _stack = new Cell[config.InitialStackSize];
        _registers = new Cell[Math.Max(config.InitialRegisterCount, MinRegisterCount)];
        _bindingTrail = new int[config.InitialBindingTrailSize];
        _extraTrail = new ExtraTrailEntry[config.InitialExtraTrailSize];
        _gcThreshold = config.GcThreshold;
        // the GC fuzz/bisect env overrides (SHUMWAY_GC_THRESHOLD /
        // GC_STRESS / GC_AT / GC_UPTO) only exist in -p:ShumwayDiag=true
        // builds; a normal build never reads the environment here. The fuzz
        // fields and their (branch-predicted) checks in MaybeCollectHeap stay,
        // because the test suite also drives them programmatically
        // (GcStressMode / ActivationConfig).
        DiagReadGcOverrides();
        RearmSafePointLimit();
    }

    /// <summary>diag-build-only env overrides for the ADR-016 GC:
    /// watermark replacement, every-safe-point stress mode (fuzz), and the
    /// collect-at-exactly-N / collect-up-to-N bisection knobs. Stripped from
    /// normal builds via <c>[Conditional("SHUMWAY_DIAG")]</c>.</summary>
    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private void DiagReadGcOverrides()
    {
        if (int.TryParse(System.Environment.GetEnvironmentVariable("SHUMWAY_GC_THRESHOLD"), out int gcThr))
            _gcThreshold = gcThr;
        _gcStressMode = System.Environment.GetEnvironmentVariable("SHUMWAY_GC_STRESS") == "1";
        if (int.TryParse(System.Environment.GetEnvironmentVariable("SHUMWAY_GC_AT"), out int gcAt))
            _gcOnlyAt = gcAt;
        if (int.TryParse(System.Environment.GetEnvironmentVariable("SHUMWAY_GC_UPTO"), out int gcUpTo))
            _gcUpTo = gcUpTo;
        // fold the knobs into the single steady-state flag
        // MaybeCollectHeap's inlined guard tests.
        UpdateGcDiagActive();
    }

    /// <summary>Drops the attribute record of a variable whose ATTVAR-restoring
    /// trail entry the cut just discarded.
    ///
    /// <para>The record outlives the binding because a backtrack restores the
    /// ATTVAR cell and would find its constraints gone otherwise — so it may be
    /// dropped exactly when the entry that would do that restoring is dropped,
    /// and not before. The cut drops it when the cell is younger than the
    /// surviving choice point, which means an outer backtrack truncates the
    /// cell away entirely and there is nothing left to restore.</para>
    ///
    /// <para>Without this the table grows one dead record per constrained
    /// variable for the life of the query, and because the record is a GC root
    /// it holds the variable's whole term with it — which is what made a lazy
    /// DCG retain every window it had already consumed.</para></summary>
    private bool DropDeadAttrRecord(int home)
    {
        // Still an attributed variable — the binding was undone, or this entry
        // was about something else at the same address. Nothing to drop.
        if ((uint)home < (uint)_heapTop && _heap[home].Tag == Tag.AttVar) return false;
        AttrDropRecord(home);
        return true;
    }

    private static void Validate(ActivationConfig c)
    {
        if (c.InitialHeapSize <= 0) throw new ArgumentException("InitialHeapSize must be > 0", nameof(c));
        if (c.InitialStackSize <= 0) throw new ArgumentException("InitialStackSize must be > 0", nameof(c));
        if (c.InitialRegisterCount <= 0) throw new ArgumentException("InitialRegisterCount must be > 0", nameof(c));
        if (c.InitialBindingTrailSize <= 0) throw new ArgumentException("InitialBindingTrailSize must be > 0", nameof(c));
        if (c.InitialExtraTrailSize <= 0) throw new ArgumentException("InitialExtraTrailSize must be > 0", nameof(c));
    }

    public ActivationConfig Config => _config;

    // ----- Heap accessors -----

    public int HeapTop => _heapTop;
    public int HeapCapacity => _heap.Length;
    public int Hb => _hb;

    /// <summary>ADR-035 D5+ (Set Next Statement) — trail every binding, not only those the
    /// HB check requires for backtracking. The HB optimisation skips trailing a binding to
    /// a variable younger than the newest choice point (backtracking discards that heap
    /// wholesale, so undoing is pointless) — which also makes such bindings unrecoverable
    /// for anyone else. A debugger that rewinds execution to an earlier goal restores state
    /// by unwinding the trail to a recorded mark, and that only restores everything if
    /// everything was trailed. Implemented by pinning <see cref="Hb"/> at
    /// <see cref="int.MaxValue"/> (every write to it goes through <see cref="AssignHb"/>):
    /// the per-bind hot path keeps its single <c>addr &lt; _hb</c> compare — zero new
    /// branches — and only the cold per-choice-point assignments pay a predicted branch.
    /// Set by the debug session for the queries it watches; extra trail growth is a
    /// debug-only cost.</summary>
    public bool TrailEverything
    {
        get => _trailEverything;
        set
        {
            _trailEverything = value;
            if (value) _hb = int.MaxValue;
        }
    }
    [EditorBrowsable(EditorBrowsableState.Never)] public bool _trailEverything;

    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.Fixed)]
    private void AssignHb(int value) => _hb = _trailEverything ? int.MaxValue : value;

    /// <summary>Monotonic count of WAM heap cells reserved over this engine's
    /// lifetime (never decremented by backtracking). A deterministic,
    /// wall-clock-independent metric for allocation-affecting changes.</summary>
    public long CellsAllocated => _cellsReclaimed + _heapTop;

    public Cell GetHeap(int idx) => _heap[idx];

    /// <summary>Writes a cell directly without trailing. Use for setting up state, not
    /// for binding variables — for that, call <see cref="Bind"/>. An ATTVAR cell is the
    /// variable only in its home slot: written anywhere else it goes in as a REF to it,
    /// because a copy is a second variable the attribute table does not know.</summary>
    public void SetHeap(int idx, Cell value)
        => _heap[idx] = value.Tag == Tag.AttVar && value.AsHeapIndex != idx
            ? Cell.Ref(value.AsHeapIndex) : value;

    /// <summary>Reserves <paramref name="count"/> uninitialised cells on the heap and returns
    /// the index of the first one.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public int AllocateHeap(int count)
    {
        if (count <= 0) ThrowBadAlloc();
        int newTop = _heapTop + count;
        if (newTop > _heap.Length) EnsureHeapCapacity(count);
        int start = _heapTop;
        _heapTop = newTop;
        return start;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ThrowBadAlloc()
        => throw new ArgumentOutOfRangeException("count");

    /// <summary>Allocates a fresh unbound variable on the heap (a self-pointing REF) and
    /// returns its index.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public int AllocateHeapUnbound()
    {
        int idx = _heapTop;
        if (idx + 1 > _heap.Length) EnsureHeapCapacity(1);
        _heap[idx] = Cell.UnboundVar(idx);
        _heapTop = idx + 1;
        return idx;
    }

    // ----- Stack & registers -----

    public int StackTop => _stackTop;
    public int StackCapacity => _stack.Length;
    public int RegisterCount => _registers.Length;

    /// <summary>Reads a raw cell from the stack. The interpretation depends on context —
    /// frame control slots (CE / CP / B / BP / trail tops) hold raw <c>long</c> values
    /// rather than tagged cells; argument slots inside choice points hold A-register
    /// snapshots; Y-slots hold permanent variables.</summary>
    public Cell GetStack(int idx) => _stack[idx];

    // ----- Environment frame layout (ADR-005) -----

    /// <summary>Offset of <c>CE</c> (previous environment) within a frame.</summary>
    public const int EnvCeOffset = 0;

    /// <summary>Offset of <c>CP</c> (saved continuation point) within a frame.</summary>
    public const int EnvCpOffset = 1;

    /// <summary>Offset of the live-permanent count within a frame (ADR-016).
    /// Holds the number of Y slots the heap GC should treat as roots for
    /// this frame — written by <see cref="Allocate"/> (the full count) and
    /// lowered by <see cref="TrimEnv"/> to the compiler's live-Y count, so
    /// a stop-the-world collector can scan exactly the live permanents of
    /// every frame on the environment chain without decoding bytecode.
    /// The count is a prefix (Y1..Yn) because the compiler numbers
    /// longer-lived permanents lower.</summary>
    public const int EnvNOffset = 2;

    /// <summary>Offset of <c>Y1</c> within a frame. <c>Yk</c> is at <c>EnvY1Offset + (k-1)</c>.</summary>
    public const int EnvY1Offset = 3;

    /// <summary>Size in cells of an environment frame with <paramref name="numPermanents"/> Y slots.</summary>
    public static int EnvSize(int numPermanents) => 3 + numPermanents;

    /// <summary>Env trimming. Shrinks the
    /// current environment frame to keep only
    /// <paramref name="numLivePerms"/> Y slots, reclaiming the stack
    /// space the dead slots occupied so subsequent pushes pack
    /// tighter. The compile-time analysis side
    /// (<c>ClauseCompiler.ComputeLivePermsAfterEachGoal</c>) emits
    /// the right <c>num_live_perms</c> operand on every Call /
    /// CallBuiltin; the interpreter's handlers call here to apply it.
    ///
    /// <para><b>CP-frame protection:</b> the trim must
    /// never push <c>_stackTop</c> below the top of the most recent
    /// choice-point frame. Doing so would let the next stack push
    /// (a sub-call's CP, a sub-call's env, etc.) overwrite the
    /// active CP's saved slots — and on backtrack the CP restore
    /// would read back corrupted state. The check raises
    /// <c>desired</c> to <c>_b + CpSize(arity_at_b)</c> when the
    /// computed shrink would intrude on the active CP frame, so the
    /// trim degrades to a no-op for that call without losing
    /// correctness. (This protects both bytecode try_me_else CPs
    /// and IL choice points uniformly — they share the same _b
    /// chain.)</para></summary>
    public void TrimEnv(int numLivePerms)
    {
        // A negative count is the compiler's no-trim sentinel, emitted for a
        // clause's last goal: there the environment is the caller's (the
        // clause has no frame) or is about to be deallocated, so trimming it
        // would corrupt the caller's frame.
        if (numLivePerms < 0) return;
        if (_e < 0) return;
        int desired = _e + EnvSize(numLivePerms);
        bool clamped = false;
        if (_b >= 0)
        {
            int cpArity = (int)_stack[_b + CpArityOffset].Data;
            int cpTop = _b + CpSize(cpArity);
            if (cpTop > desired) { desired = cpTop; clamped = true; }
        }
        if (_stackTop > desired) _stackTop = desired;
        // ADR-016: only lower the recorded Y-slot count when the trim
        // actually reclaimed slots. When the CP-protection clamp prevents
        // the trim, the frame keeps all its slots — and they are live (an
        // in-progress choice point can still backtrack into them), so the
        // heap GC must continue to scan them as roots. Lowering the count
        // to numLivePerms in that case would let the collector reclaim
        // heap a later backtrack still needs.
        if (!clamped)
            _stack[_e + EnvNOffset] = Cell.RawInt(numLivePerms);
    }

    // ----- catch/3 frame stack -----

    private const long CatchTrailPush = 0;
    /// <summary>A push record whose frame was already reclaimed on a
    /// deterministic exit. The record stays where it is -- the entries the
    /// guarded goal wrote after it are still live, and the nested driver's
    /// failure path does not rewind this trail -- so it is neutered in place
    /// rather than removed. Undoing it does nothing, which is right: the
    /// frame it would have removed is gone.</summary>
    private const long CatchTrailReclaimed = 2;
    private const long CatchTrailDeactivate = 1;

    /// <summary>Number of catch frames on the stack (active or not).</summary>
    public int CatchFrameCount => _catchFrames.Count;

    /// <summary>The frames below this index are counted by a driver further
    /// down the C# stack, which resolves balls and deactivates frames by
    /// index: none of them is given back while it runs, or a frame opened
    /// above it would take the index of one it holds. A driver sets it to
    /// <see cref="CatchFrameCount"/> on entry and restores it on every
    /// exit.</summary>
    public int CatchFramesHeld { get; set; }

    internal static readonly bool CatchDiag =
        System.Environment.GetEnvironmentVariable("SHUMWAY_CATCH_DIAG") == "1";

    /// <summary>The nested-driver failure path: a still-active frame the
    /// failed goal opened (its '$catch_end' only fires on success) must stop
    /// catching — a later ball must not route into the dead goal. It cannot
    /// be removed, though: the goal's push/deactivate records are still on
    /// the extra trail (the driver does not rewind it on failure), and the
    /// outer unwind replays them against this stack — a physically shorter
    /// stack then underflows the replay (their clpb's hook-failure inside
    /// \+ was the finder). Deactivate trailed instead; each frame dies when
    /// its own push entry unwinds.</summary>
    public void DeactivateCatchFramesAbove(int count)
    {
        for (int i = _catchFrames.Count - 1; i >= count; i--)
        {
            if (!_catchFrames[i].Active) continue;
            CatchFrame f = _catchFrames[i];
            f.Active = false;
            _catchFrames[i] = f;
            _topActiveCatch = f.ActiveBelow;
            if (CatchDiag)
                System.Console.Error.WriteLine($"[catch] deact-above idx={i} xTop={_extraTrailTop}");
            EnsureExtraTrailCapacity(1);
            f.DeactivateRecord = _extraTrailTop;
            _catchFrames[i] = f;
            Diagnostics.CommitTrace.Note(CellsAllocated,
                Diagnostics.CommitTrace.Kind.Trail,
                (int)TrailType.CatchFrame, _extraTrailTop);
            _extraTrail[_extraTrailTop++] = new ExtraTrailEntry
            {
                Type = TrailType.CatchFrame,
                HeapIdx = i,
                OldValue = new Cell(CatchTrailDeactivate),
                BindingTrailMarker = _bindingTrailTop,
            };
        }
        if (_catchScanFrom >= count) _catchScanFrom = count - 1;
    }

    /// <summary>Reads the catch frame at <paramref name="index"/>.</summary>
    public CatchFrame GetCatchFrame(int index) => _catchFrames[index];

    /// <summary>Pushes a catch frame for a <c>catch/3</c> entry, snapshotting
    /// the live machine. The push is recorded on the extra trail, so
    /// backtracking past the catch removes the frame again.
    /// <paramref name="catcherHeapIdx"/> and <paramref name="recoveryHeapIdx"/>
    /// name heap slots that must already be allocated (so the snapshot's
    /// heap top covers them and they survive a caught throw's truncation).
    ///
    /// <para>The recovery continuation — where the enclosing clause resumes
    /// after recovery — is the current environment's CE / CP header: this
    /// method must be called as the first goal of the catch goal-helper, so
    /// the live environment is that helper's frame and its header points at
    /// the clause that contained the original <c>catch/3</c>.</para></summary>
    public void PushCatchFrame(int catcherHeapIdx, int recoveryHeapIdx)
    {
        ReclaimDeadCatchFrames();
        int index = _catchFrames.Count;
        _catchScanFrom = index;          // the new frame is active and on top
        _catchFrames.Add(new CatchFrame
        {
            CatcherHeapIdx = catcherHeapIdx,
            RecoveryHeapIdx = recoveryHeapIdx,
            Active = true,
            SnapB = _b,
            SnapE = _e,
            SnapHeapTop = _heapTop,
            SnapHb = _hb,
            SnapBindingTrailTop = _bindingTrailTop,
            SnapExtraTrailTop = _extraTrailTop,
            SnapGuardContTop = _guardContTop,
            SnapPendingWakeups = _pendingWakeups.Count,
            SnapAllSolutions = _allSolutions?.Count ?? 0,
            RecoveryE = (int)_stack[_e + EnvCeOffset].Data,
            RecoveryCp = (int)_stack[_e + EnvCpOffset].Data,
            PushRecord = _extraTrailTop,
            DeactivateRecord = -1,
            ActiveBelow = _topActiveCatch,
        });
        _topActiveCatch = index;
        if (CatchDiag)
            System.Console.Error.WriteLine($"[catch] push idx={index} xTop={_extraTrailTop}");
        EnsureExtraTrailCapacity(1);
        Diagnostics.CommitTrace.Note(CellsAllocated,
            Diagnostics.CommitTrace.Kind.Trail,
            (int)TrailType.CatchFrame, _extraTrailTop);
        _extraTrail[_extraTrailTop++] = new ExtraTrailEntry
        {
            Type = TrailType.CatchFrame,
            HeapIdx = index,
            OldValue = new Cell(CatchTrailPush),
            BindingTrailMarker = _bindingTrailTop,
        };
        // Lower the heap boundary like a choice point would: a caught throw
        // rolls the heap back to here, so every binding the guarded goal
        // makes to an older cell must be trailed to be reversible. The
        // pre-catch _hb is kept in the frame's snapshot and restored on a
        // catch (UnwindToCatchFrame).
        AssignHb(_heapTop);
    }

    /// <summary>Deactivates the top-most still-active catch frame: control
    /// has left its guarded goal, so a later throw must not be caught
    /// there. The change is trailed, so backtracking into the guarded goal
    /// re-activates it. A no-op when there is no active frame.</summary>
    public void DeactivateTopCatchFrame()
    {
        ReclaimDeadCatchFrames();
        for (int i = System.Math.Min(_catchScanFrom, _catchFrames.Count - 1);
             i >= 0; i--)
        {
            if (!_catchFrames[i].Active) continue;
            CatchFrame f = _catchFrames[i];
            _topActiveCatch = f.ActiveBelow;
            if (TryReclaimCatchFrame(i, f))
            {
                _catchScanFrom = i - 1;
                return;
            }
            f.Active = false;
            f.DeactivateRecord = _extraTrailTop;
            _catchFrames[i] = f;
            if (CatchDiag)
                System.Console.Error.WriteLine($"[catch] deact idx={i} xTop={_extraTrailTop}");
            EnsureExtraTrailCapacity(1);
            Diagnostics.CommitTrace.Note(CellsAllocated,
                Diagnostics.CommitTrace.Kind.Trail,
                (int)TrailType.CatchFrame, _extraTrailTop);
            _extraTrail[_extraTrailTop++] = new ExtraTrailEntry
            {
                Type = TrailType.CatchFrame,
                HeapIdx = i,
                OldValue = new Cell(CatchTrailDeactivate),
                BindingTrailMarker = _bindingTrailTop,
            };
            // Everything above i is now closed, so the next search starts
            // below it rather than walking them again.
            _catchScanFrom = i - 1;
            return;
        }
        _catchScanFrom = -1;
    }

    /// <summary>Drops a frame outright instead of parking it, when nothing can
    /// come back for it. A frame is otherwise reclaimed only by backtracking,
    /// through its push record, so a deterministic loop accumulated one per
    /// catch/3 forever -- about 230 bytes a call, and four million calls were
    /// most of a gigabyte.
    ///
    /// <para>Two conditions, both necessary. The frame must be the top one, or
    /// removing it would renumber the frames above that other trail records
    /// name. And no choice point may have outlived the guarded goal
    /// (<c>_b &lt;= SnapB</c>), since that is exactly what could re-enter it and
    /// need the catcher live again; a cut that took choice points from below
    /// the catch is fine too, because backtracking then leaves the catch
    /// entirely and would have removed the frame anyway.</para>
    ///
    /// <para>The push record cannot be removed with it -- the guarded goal's
    /// own records sit after it and the nested driver's failure path does not
    /// rewind this trail -- so it is neutered in place, unless it happens to
    /// be the last entry, in which case the trail shrinks too and a loop like
    /// `catch(true, _, true)` costs nothing at all. The record is identified
    /// before being touched: the frame recorded the trail top before writing
    /// it, so it sits at SnapExtraTrailTop, and it is verified to still be
    /// this frame's push before anything is written.</para></summary>
    private bool TryReclaimCatchFrame(int i, in CatchFrame f)
    {
        if (i != _catchFrames.Count - 1 || i < CatchFramesHeld) return false;
        if (_b > f.SnapB) return false;
        int rec = f.PushRecord;
        if (!IsCatchRecord(rec, i, CatchTrailPush)) return false;
        // A younger choice point at the address of one a cut removed: what follows
        // lowers the trails and the boundary to the frame's, below what it saved.
        if (ExtraTopAtB() > rec) return false;
        if (CatchDiag)
            System.Console.Error.WriteLine($"[catch] reclaim idx={i} rec={rec} xTop={_extraTrailTop}");
        NeuterCatchRecord(rec);
        PopReclaimedRecordsDownTo(rec);
        _catchFrames.RemoveAt(i);
        // What the guarded goal trailed only because the frame raised the
        // boundary is undone by nothing now: the trail keeps what a choice
        // point or a live frame below still needs, and the boundary goes back
        // to where it was. Without this a binding inside a catch/3 in a
        // deterministic loop cost a trail entry per call, for good.
        CompactTrails(_b, Math.Min(f.SnapBindingTrailTop, _bindingTrailTop),
            Math.Min(rec, _extraTrailTop), HeapTopAtB());
        if (!_trailEverything) AssignHb(f.SnapHb);
        return true;
    }

    /// <summary>Gives back the closed frames on top that nothing can come
    /// back to: inactive, with every choice point of their guarded goal gone
    /// (<c>_b &lt;= SnapB</c>), which is what a cut after a catch/3 whose goal
    /// left one does. Such a frame could only be removed by its push record
    /// unwinding, and a deterministic loop never unwinds: one frame and two
    /// records a call. Run where a frame is opened or closed, so the tiers,
    /// which reach catch/3 through those builtins, all give them back.</summary>
    private void ReclaimDeadCatchFrames()
    {
        while (_catchFrames.Count > CatchFramesHeld)
        {
            int i = _catchFrames.Count - 1;
            CatchFrame f = _catchFrames[i];
            if (f.Active || _b > f.SnapB) return;
            if (!IsCatchRecord(f.PushRecord, i, CatchTrailPush)
                || !IsCatchRecord(f.DeactivateRecord, i, CatchTrailDeactivate)) return;
            if (CatchDiag)
                System.Console.Error.WriteLine($"[catch] reclaim-dead idx={i} xTop={_extraTrailTop}");
            // Neutered in place, never popped: a mark taken since the frame
            // died may sit above them with no choice point to show it (a
            // CP-free guard's marks live in IL locals, ADR-031), and a top
            // below that mark makes its restore unwind past the end. The
            // next compacting cut drops them (the watermark is lowered).
            NeuterCatchRecord(f.DeactivateRecord);
            NeuterCatchRecord(f.PushRecord);
            _catchFrames.RemoveAt(i);
            if (_catchScanFrom >= _catchFrames.Count) _catchScanFrom = _catchFrames.Count - 1;
        }
    }

    private bool IsCatchRecord(int rec, int frame, long kind) =>
        rec >= 0 && rec < _extraTrailTop
        && _extraTrail[rec].Type == TrailType.CatchFrame
        && _extraTrail[rec].OldValue.Data == kind
        && _extraTrail[rec].HeapIdx == frame;

    // A record of a frame that is gone: it stays where it is, undoing nothing,
    // until a compaction drops it or an unwind passes it. The trail shrinks
    // only at a frame's deterministic exit, over its own records
    // (PopReclaimedRecordsDownTo): every mark taken before the frame lies at or
    // below its push record. A frame that died earlier may have records under a
    // mark taken since, with no choice point to show it (a guard's marks in IL
    // locals, ADR-031), and a top below that mark makes the restore unwind to a
    // position that no longer exists.
    private void NeuterCatchRecord(int rec)
    {
        ExtraTrailEntry e = _extraTrail[rec];
        e.OldValue = new Cell(CatchTrailReclaimed);
        _extraTrail[rec] = e;
        // Below where the last compaction stopped it would never be walked again,
        // and a loop that cuts after each catch would keep one for good.
        if (rec < _compactedExtra)
        {
            _compactedExtra = rec;
            _compactedBinding = Math.Min(_compactedBinding, e.BindingTrailMarker);
        }
    }

    // The reclaimed records on top of the trail, down to the frame's own push
    // record and no further: what lies below it may be under a live mark.
    private void PopReclaimedRecordsDownTo(int rec)
    {
        while (_extraTrailTop > rec
               && _extraTrail[_extraTrailTop - 1].Type == TrailType.CatchFrame
               && _extraTrail[_extraTrailTop - 1].OldValue.Data == CatchTrailReclaimed)
            _extraTrailTop--;
    }

    // The extra trail top the newest choice point saved, 0 with none.
    private int ExtraTopAtB()
    {
        if (_b < 0) return 0;
        int arity = (int)_stack[_b + CpArityOffset].Data;
        return (int)_stack[_b + CpExtraTrailOffset(arity)].Data;
    }

    // The heap top of the newest choice point, 0 with none.
    private int HeapTopAtB()
    {
        if (_b < 0) return 0;
        int arity = (int)_stack[_b + CpArityOffset].Data;
        return (int)_stack[_b + CpHeapTopOffset(arity)].Data;
    }

    /// <summary>Rolls the machine back to the state captured when catch
    /// frame <paramref name="index"/> was pushed — undoing everything the
    /// guarded goal did — and resumes at that catch's recovery
    /// continuation. The extra-trail unwind also discards that frame and
    /// every frame above it. Used by the throw handler after a catcher has
    /// matched; the caller then runs the recovery goal.</summary>
    /// <summary>SHUMWAY_ATTR_VERIFY=1 debug sweep: reports any live attvar
    /// whose stored attribute index dangles above the current heap top —
    /// i.e. a truncation that outran the attr trail. The first site that
    /// logs is the truncation that lost the restore.</summary>
    public void DebugSweepAttrTable(string site)
    {
        foreach (var (home, module, value) in AttrAll())
        {
            if (home >= _heapTop || _heap[home].Tag != Tag.AttVar) continue;
            if (value >= _heapTop)
                System.Console.Error.WriteLine(
                    $"[ATTR-SWEEP] {site}: var@{home} module={AtomTable.GetById(module)?.Name}"
                    + $" attr->heap[{value}] >= heapTop={_heapTop}");
        }
    }

    public static readonly bool AttrSweepEnabled =
        System.Environment.GetEnvironmentVariable("SHUMWAY_ATTR_VERIFY") == "1";

    public void UnwindToCatchFrame(int index)
    {
        _catchScanFrom = _catchFrames.Count - 1;   // upper bound; see the field
        if (CatchDiag)
            System.Console.Error.WriteLine($"[catch] unwindTo idx={index} count={_catchFrames.Count} xTop={_extraTrailTop}");
        CatchFrame f = _catchFrames[index];
        // setup_call_cleanup/3: an exception unwinding to this frame discards
        // every choice-point scope above it — fire the cleanup of any registered
        // scope that is being abandoned (its Goal's CPs sit above the frame's
        // snapshot level). The drain runs at the recovery goal's first safe point.
        if (HasCleanupHandlers) FireCleanupsAbove(f.SnapB, heapIntact: false);
        if (AttrSweepEnabled)
        {
            int attrEntries = 0, oldHomeEntries = 0;
            for (int i = f.SnapExtraTrailTop; i < _extraTrailTop; i++)
                if (_extraTrail[i].Type == TrailType.AttrModify)
                {
                    attrEntries++;
                    if (_attrTrailLog[_extraTrail[i].HeapIdx].Home < 100) oldHomeEntries++;
                }
            System.Console.Error.WriteLine(
                $"[ATTR-SWEEP] pre_catch_unwind frame={index}/{_catchFrames.Count}"
                + $" snapX={f.SnapExtraTrailTop} xTop={_extraTrailTop}"
                + $" snapH={f.SnapHeapTop} hTop={_heapTop}"
                + $" attrEntriesAbove={attrEntries} queryVarHomes={oldHomeEntries}"
                + $" attrLogCount={_attrTrailLog.Count}");
        }
        UnwindTrails(f.SnapBindingTrailTop, f.SnapExtraTrailTop);
        _cellsReclaimed += _heapTop - f.SnapHeapTop;
        _heapTop = f.SnapHeapTop;
        AssignHb(f.SnapHb);
        if (AttrSweepEnabled) DebugSweepAttrTable("catch_unwind");
        AbandonAbove(f.SnapB, f.SnapPendingWakeups, f.SnapAllSolutions, f.SnapGuardContTop);
        // The recovery goal runs as a fresh predicate activation, so its cut
        // barrier is the restored choice-point level.
        _b0 = f.SnapB;
        _e = f.RecoveryE;
        _cp = f.RecoveryCp;
        _stackTop = f.SnapE;
        ReleaseUnderPressure();
        Debug?.OnUnwind(this);   // ADR-035: the goals the ball left have no port
    }

    /// <summary>The findall/bagof/setof calls opened past the first <paramref
    /// name="kept"/> will not collect: a later call would record into one, and
    /// what they hold is memory.</summary>
    public void AbandonSolutions(int kept)
    {
        if (_allSolutions is not { } open || open.Count <= kept) return;
        for (int i = kept; i < open.Count; i++) open[i].ChargedTo = null;
        open.RemoveRange(kept, open.Count - kept);
        _topSolutions = open.Count > 0 ? open[^1] : null;
    }

    // The rest of what the goals above choice point b had going, for whatever
    // goes back to b without backtracking: the caller has restored the trails
    // and the heap.
    private void AbandonAbove(int b, int pendingWakeups, int allSolutions, int guardContTop)
    {
        // Wakeups those goals queued name heap cells that are gone.
        _pendingWakeups.Truncate(pendingWakeups);
        AbandonSolutions(allSolutions);
        // Before anything pushes a choice point: a frame at the address of a
        // dead entry would resume that entry's goal. What a hook raises is
        // dropped: at a catch, the ball in flight wins.
        _wasmLowestCut = int.MaxValue;
        DropIlChoicePointsAbove(b);
        _b = b;
        // ADR-033 — drop guard-continuation entries those goals pushed.
        _guardContTop = guardContTop;
    }

    /// <summary>ADR-035 D5+: where the debugger can put the machine back
    /// to.</summary>
    public readonly record struct MachineMark(
        int B, int B0, int BindingTrailTop, int ExtraTrailTop, int HeapTop,
        int PendingWakeups, int AllSolutions, int GuardContTop);

    public MachineMark TakeMark() => new(
        _b, _b0, _bindingTrailTop, _extraTrailTop, _heapTop,
        _pendingWakeups.Count, _allSolutions?.Count ?? 0, _guardContTop);

    /// <summary>Puts the machine back to <paramref name="mark"/>, which the
    /// caller has validated, abandoning what the goals since then left as an
    /// exception to a catch/3 there would. The cleanups of the scopes it leaves
    /// are queued; the interpreter runs them before it goes on.</summary>
    public void RewindTo(in MachineMark mark)
    {
        if (HasCleanupHandlers) FireCleanupsAbove(mark.B, heapIntact: false);
        UnwindTrails(mark.BindingTrailTop, mark.ExtraTrailTop);
        SetHeapTop(mark.HeapTop);
        AbandonAbove(mark.B, mark.PendingWakeups, mark.AllSolutions, mark.GuardContTop);
        _b0 = mark.B0;
    }

    /// <summary>
    /// Pushes an environment frame with <paramref name="numPermanents"/> Y slots onto the
    /// stack, saving the current <see cref="E"/> as CE and <see cref="Cp"/> as CP. The Y
    /// slots hold no term until their first store; the compiler guarantees each Y is
    /// written by an instruction (e.g. <c>get_variable</c>) before any read. After the call
    /// <see cref="E"/> points at the new frame.
    /// </summary>
    // Out of line: the interpolated string would make every Allocate set up
    // and zero a frame for it, as PushChoicePoint's did (ADR-058).
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void TraceAlloc(int numPermanents)
        => System.Console.Error.WriteLine(
            $"[cp-stack] alloc(n={numPermanents}) _b={_b} _e={_e} _stackTop={_stackTop} -> newE={_stackTop}");

    public void Allocate(int numPermanents)
    {
        if (numPermanents < 0)
            throw new ArgumentOutOfRangeException(nameof(numPermanents));

        int frameSize = EnvSize(numPermanents);
        EnsureStackCapacity(frameSize);

        if (TraceCpStack) TraceAlloc(numPermanents);
        int newE = _stackTop;
        // CE / CP / N are control words: tag them RawInt (ADR-016) so the
        // heap GC never mistakes one for a heap Ref. N is the per-frame
        // live-permanent count the GC reads (via (int)Data) to scan Y-slots.
        _stack[newE + EnvCeOffset] = Cell.RawInt(_e);
        _stack[newE + EnvCpOffset] = Cell.RawInt(_cp);
        _stack[newE + EnvNOffset] = Cell.RawInt(numPermanents);
        // Y slots are left uninitialised — tagged Cell.RawInt(0), which the heap
        // GC's conservative stack scan skips (it is not a Ref), and which is
        // never read: standard WAM codegen writes a permanent at its first
        // occurrence (get_variable_y / put_variable_y / unify_variable_y, all of
        // which overwrite the slot — put_variable_y allocates its own heap var)
        // before any later occurrence reads it. Eagerly allocating a fresh
        // heap-unbound var per permanent here (an earlier design, for Deref/Unify
        // uniformity) was pure garbage in permanent-heavy loops — the slot is
        // overwritten by the very next instruction, so the cell is immediately
        // dead and drives the heap GC. Lazy allocation (this) matches a textbook
        // WAM, where `allocate` does not touch the Y slots.
        for (int i = 0; i < numPermanents; i++)
            _stack[newE + EnvY1Offset + i] = Cell.RawInt(0);
        _stackTop = newE + frameSize;
        _e = newE;
    }

    /// <summary>
    /// Restores <see cref="Cp"/> and <see cref="E"/> from the current frame, and
    /// reclaims the popped frame's stack space when no choice point protects it
    /// (the standard WAM environment trimming on deallocate). Without the
    /// reclamation a deterministic tail-recursive loop — which runs
    /// <c>deallocate; execute</c> every iteration and never backtracks — would
    /// leave each frame in place and grow the stack by one frame per iteration,
    /// forcing repeated stack-array reallocation (visible as a large
    /// <c>Buffer.Memmove</c> share in a profile).
    /// </summary>
    public void Deallocate()
    {
        if (_e < 0)
            throw new InvalidOperationException("Deallocate called without an active environment frame.");
        int oldE = _e;
        _cp = (int)_stack[oldE + EnvCpOffset].Data;
        _e = (int)_stack[oldE + EnvCeOffset].Data;
        // _b is the most recent choice point's stack index. _b < oldE means
        // every live CP sits below the just-popped frame, so nothing at or above
        // oldE is live (the frame was the topmost region) and its space is free.
        // When a CP is at or above oldE (the clause body left an open choice
        // point) the frame must stay — a backtrack could reactivate it — so the
        // reclamation degrades to the original no-op. Only ever lowers _stackTop.
        //
        // The floor is not oldE: a cut-discarded choice point may sit dead
        // directly below the frame (try_me_else pushed per call, killed by the
        // clause's cut), and stopping at oldE leaks its slots forever on LCO
        // loops — a lazy DCG grew ~15 dead slots per parsed line. Everything
        // live on the control stack is reachable from the E-chain or the
        // B-chain, and both grow upward (a CP's saved CE frame predates the
        // CP; a frame's CE parent predates it), so the true top of live stack
        // is max(E's frame end, B's frame end) — reclaim down to it.
        if (_b < oldE && _stackTop > oldE)
        {
            int eTop = 0;
            if (_e >= 0)
            {
                int n = (int)_stack[_e + EnvNOffset].Data;
                eTop = _e + EnvSize(n < 0 ? 0 : n);
            }
            int bTop = 0;
            if (_b >= 0)
            {
                int ar = (int)_stack[_b + CpArityOffset].Data;
                bTop = _b + CpSize(ar);
            }
            int live = eTop > bTop ? eTop : bTop;
            _stackTop = live < oldE ? live : oldE;
        }
    }

    /// <summary>Reads the <c>Y(k+1)</c> slot of the current environment frame.</summary>
    // the inline throw blocked JIT inlining of these two,
    // which every Y-slot opcode in both tiers calls. Hoisted to the cold
    // ThrowNoEnv helper (the ThrowBadAlloc pattern) + AggressiveInlining.
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public Cell GetY(int slot)
    {
        if (_e < 0) ThrowNoEnv();
        return _stack[_e + EnvY1Offset + slot];
    }

    /// <summary>ADR-035 — a Y slot of a named environment, rather than the current one:
    /// a debugger reads the variables of every frame on the stack, not just the
    /// innermost.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.Fixed)]
    public Cell GetY(int env, int slot)
    {
        if (env < 0) ThrowNoEnv();
        return _stack[env + EnvY1Offset + slot];
    }

    /// <summary>ADR-035 — the environment chain from <paramref name="e"/> outwards,
    /// innermost first. These are exactly the clauses that have a frame, in call order,
    /// which is what lets a debugger line each stack frame up with the environment its
    /// variables live in.</summary>
    public IEnumerable<int> EnumerateEnvChain(int e)
    {
        while (e >= 0)
        {
            yield return e;
            int prevE = (int)_stack[e + EnvCeOffset].Data;
            if (prevE == e || prevE < 0) yield break;
            e = prevE;
        }
    }

    /// <summary>ADR-035 — the return address an environment frame saved at allocate: the
    /// caller's continuation, authoritative for the frame walk (unlike the Cp register,
    /// which between two calls of a clause body still holds the completed previous call's
    /// return — dead state).</summary>
    public int EnvSavedCp(int e) => e >= 0 ? (int)_stack[e + EnvCpOffset].Data : -1;

    // ADR-035 D5+ — Set Next Statement onto a sibling clause's head: after rewinding to
    // the caller's goal and re-running its argument setup, the next dispatch of that call
    // enters the chosen clause instead of the predicate's entry. The entry function (built
    // by the debug service, which knows the predicate's clause table) receives the
    // activation at the dispatch point — arguments loaded, Cp/B0 set — pushes the
    // clause-alternative choice point for the clauses after the chosen one (standard
    // Prolog: if the chosen clause fails and did not cut, the following clauses are
    // tried), and returns the clause's code address. One-shot, consumed at the first
    // dispatch whatever its target.
    private int _debugClauseEntryPred = -1;
    private Func<Activation, int>? _debugClauseEntryEnter;

    public void ArmDebugClauseEntry(int predicateAddress, Func<Activation, int> enter)
    {
        _debugClauseEntryPred = predicateAddress;
        _debugClauseEntryEnter = enter;
    }

    public bool DebugClauseEntryArmed => _debugClauseEntryPred >= 0 && !DebugClauseEntryHeld;

    /// <summary>Set while a goal other than the one the entry was armed for
    /// runs: a cleanup, before the program goes on.</summary>
    public bool DebugClauseEntryHeld { get; set; }

    /// <summary>The predicate a pending re-enter targets (-1 when none): while a stop
    /// holds one, its clause heads remain Set Next Statement targets — the user may
    /// change which clause to enter any number of times before resuming.</summary>
    public int DebugClauseEntryPredicate => _debugClauseEntryPred;

    /// <summary>Cancels a pending re-enter: any other successful Set Next Statement while
    /// one is armed means the user changed their mind away from it.</summary>
    public void DisarmDebugClauseEntry()
    {
        _debugClauseEntryPred = -1;
        _debugClauseEntryEnter = null;
    }

    /// <summary>ADR-035 D5+ — the debugger's destructive variable edit: resets the cell at
    /// <paramref name="addr"/> to an unbound variable, trailing the old value so
    /// backtracking (and a Set Next Statement rewind) restores the binding the program
    /// had made. The Watch-window edit builds on this: un-instantiate, or clear-then-bind
    /// to a new term. Only meaningful while the activation is stopped in a debugger.</summary>
    public void DebugUnbindCell(int addr)
    {
        TrailValueChange(addr, _heap[addr]);
        _heap[addr] = Cell.Ref(addr);
    }

    /// <summary>Consumes the armed re-enter. True (with the entry function) when the
    /// dispatch target is the armed predicate; the arm is cleared either way — it was
    /// meant for the very next call, and a different target means the world moved on.</summary>
    public bool TryTakeDebugClauseEntry(int target, out Func<Activation, int> enter)
    {
        enter = _debugClauseEntryEnter!;
        bool match = target == _debugClauseEntryPred && enter is not null;
        _debugClauseEntryPred = -1;
        _debugClauseEntryEnter = null;
        return match;
    }

    /// <summary>Writes the <c>Y(k+1)</c> slot of the current environment frame.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public void SetY(int slot, Cell value)
    {
        if (_e < 0) ThrowNoEnv();
        _stack[_e + EnvY1Offset + slot] = value;
    }

    // Not NoInlining: the JIT marks a call as not returning only when it can
    // see that the callee always throws, and then keeps no register live across it.
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowNoEnv()
        => throw new InvalidOperationException("No environment frame is active.");

    // ----- Choice-point frame layout (ADR-005) -----
    //
    // Layout: [arity | A1 .. Aarity | CE | CP | B | BP | BindingTrailTop |
    //          ExtraTrailTop | HeapTop | Hb | ViewGen | B0]
    // Total size = 11 + arity cells (CpSize).
    //
    // ViewGen (ADR-015, bytecode-level dispatch): the live
    // CurrentViewGen register at push time — the "logical update view"
    // timestamp sampled by the innermost enter_dynamic. Restored on every
    // CP restore so a CheckVisible in a dynamic chain, re-entered by
    // backtracking, reads the same view-gen its activation started with.
    // The slot is uniform across CPs even though only dynamic-chain CPs
    // semantically need it (CheckVisible is CurrentViewGen's only reader);
    // ADR-026 analyzed splitting the frame into narrow (static) / wide
    // (dynamic-chain) widths and rejected it — the measured ceiling on the
    // most CP-intensive synthetic is 0.3-1% (below noise), against ~13
    // frame-walker mask sites each a silent-corruption hazard. The tiny
    // per-CP cost buys a single uniform save/restore path.

    public const int CpArityOffset = 0;
    public const int CpArg1Offset = 1;

    public static int CpCeOffset(int arity) => 1 + arity;
    public static int CpCpOffset(int arity) => 1 + arity + 1;
    public static int CpBOffset(int arity) => 1 + arity + 2;
    public static int CpBpOffset(int arity) => 1 + arity + 3;
    public static int CpBindingTrailOffset(int arity) => 1 + arity + 4;
    public static int CpExtraTrailOffset(int arity) => 1 + arity + 5;
    public static int CpHeapTopOffset(int arity) => 1 + arity + 6;
    public static int CpHbOffset(int arity) => 1 + arity + 7;
    public static int CpViewGenOffset(int arity) => 1 + arity + 8;
    /// <summary>The cut barrier (<c>_b0</c>) in effect when this choice
    /// point was pushed. Saved/restored so a clause's deep cut
    /// (<c>get_level</c> + <c>cut</c>) reads the predicate-entry barrier
    /// even after an earlier clause's nested <c>Call</c> clobbered the
    /// global <c>_b0</c> register and a backtrack re-entered a later
    /// clause.</summary>
    public static int CpB0Offset(int arity) => 1 + arity + 9;

    /// <summary>Size in cells of a choice-point frame with <paramref name="arity"/> saved args.</summary>
    public static int CpSize(int arity) => 11 + arity;

    /// <summary>
    /// Pushes a choice point onto the stack, snapshotting the first <paramref name="arity"/>
    /// argument registers and the engine's continuation/trail/heap state. After the call
    /// <see cref="B"/> points at the new CP and <see cref="Hb"/> is bumped to the current
    /// <see cref="HeapTop"/> so that subsequent bindings of pre-CP heap cells get trailed.
    /// </summary>
    // SHUMWAY_PC_RING=1 forensics: every CP push / BP update records
    // (current P, bp) so a backtrack landing on garbage can be traced to the
    // exact push. Null (and JIT-eliminated at the record sites) by default.
    public const int CpPushRingSize = 1 << 20;
    public static readonly long[]? CpPushRing =
        System.Environment.GetEnvironmentVariable("SHUMWAY_PC_RING") == "1"
            ? new long[CpPushRingSize] : null;
    public static int CpPushRingPos;

    /// <summary>True while a hook of the choice point push or restore is on:
    /// the stack trace, the push ring, the attribute sweep, a diagnostic or a
    /// profile build. The methods carry the hooks, so compiled code tests this
    /// before its inline form and calls them when it is set (ADR-058).
    /// Reserved for generated code.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool FrameHooks = FrameHooksWith(traceCpStack: false);

    private static bool FrameHooksWith(bool traceCpStack) =>
#if SHUMWAY_DIAG || SHUMWAY_PROFILE
        true;
#else
        traceCpStack || CpPushRing is not null || AttrSweepEnabled;
#endif

    public void PushChoicePoint(int arity, int nextClauseAddr)
    {
        Diagnostics.CommitTrace.Note(CellsAllocated,
            Diagnostics.CommitTrace.Kind.Push, _b, _stackTop);
        if (arity < 0)
            throw new ArgumentOutOfRangeException(nameof(arity));
        if (CpPushRing is { } cpRing)
            cpRing[CpPushRingPos++ & (CpPushRingSize - 1)] =
                ((long)P << 32) | (uint)nextClauseAddr;
        if (arity > _registers.Length) EnsureRegisterCapacity(arity);

        Profiler.ChoicePoint();
        int size = CpSize(arity);
        EnsureStackCapacity(size);

        if (TraceCpStack) TracePush(nextClauseAddr, arity);
        int newB = _stackTop;
        // Control words are tagged RawInt (ADR-016) so the heap GC never
        // mistakes a small control value for a heap Ref; only the saved
        // A-register args below are genuine cells the collector relocates.
        _stack[newB + CpArityOffset] = Cell.RawInt(arity);
        // Args: a tiny per-element loop. Span.CopyTo's Memmove machinery
        // is slower than a plain loop for typical arities (0-3).
        for (int i = 0; i < arity; i++)
            _stack[newB + CpArg1Offset + i] = _registers[i];

        // hoist a Span<Cell> over the contiguous control
        // word block so the 10 writes share a single bounds check.
        // EnsureStackCapacity just guaranteed _stack[newB..newB+size)
        // is in range; writing back through `_stack[newB + offset] = …`
        // would re-bounds-check each one.
        int ctlBase = newB + 1 + arity;
        Span<Cell> ctl = _stack.AsSpan(ctlBase, 10);
        ctl[0] = Cell.RawInt(_e);                  // CpCeOffset
        ctl[1] = Cell.RawInt(_cp);                 // CpCpOffset
        ctl[2] = Cell.RawInt(_b);                  // CpBOffset
        ctl[3] = Cell.RawInt(nextClauseAddr);      // CpBpOffset
        ctl[4] = Cell.RawInt(_bindingTrailTop);    // CpBindingTrailOffset
        ctl[5] = Cell.RawInt(_extraTrailTop);      // CpExtraTrailOffset
        ctl[6] = Cell.RawInt(_heapTop);            // CpHeapTopOffset
        ctl[7] = Cell.RawInt(_hb);                 // CpHbOffset
        ctl[8] = Cell.RawInt(CurrentViewGen);      // CpViewGenOffset
        ctl[9] = Cell.RawInt(_b0);                 // CpB0Offset

        _stackTop = newB + size;
        _b = newB;
        AssignHb(_heapTop);
    }

    // Out of line: the interpolated string made the JIT zero an 80-byte frame
    // on every push, Tier-0 and Tier-1 alike, for a branch that never runs.
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void TracePush(int nextClauseAddr, int arity)
        => System.Console.Error.WriteLine($"[cp-stack] push  _b={_b} _e={_e} _stackTop={_stackTop} bp=0x{nextClauseAddr:X} arity={arity} -> newB={_stackTop}");

    /// <summary>
    /// Restores engine state from the current choice point and updates its BP slot to
    /// <paramref name="nextClauseAddr"/>. The CP itself is preserved so subsequent failures
    /// will retry against the new <c>nextClauseAddr</c>. <see cref="Hb"/> is reset to the
    /// just-restored <see cref="HeapTop"/> — the CP is still active so its heap boundary
    /// remains in effect.
    /// </summary>
    public void RetryMeElse(int nextClauseAddr)
    {
        if (_b < 0)
            throw new InvalidOperationException("RetryMeElse called without an active choice point.");
        int arity = RestoreCommonFromCurrentCp();
        AssignHb(_heapTop);
        if (CpPushRing is { } cpRing)
            cpRing[CpPushRingPos++ & (CpPushRingSize - 1)] =
                ((long)P << 32) | (uint)nextClauseAddr;
        _stack[_b + CpBpOffset(arity)] = Cell.RawInt(nextClauseAddr);
    }

    /// <summary>Leaves the current choice point's alternative at another
    /// address, and nothing else: for a retry that has already restored the
    /// call and then learns where its next clause is (ADR-041, amendment).</summary>
    public void SetChoicePointAlternative(int nextClauseAddr)
    {
        int arity = (int)_stack[_b + CpArityOffset].Data;
        _stack[_b + CpBpOffset(arity)] = Cell.RawInt(nextClauseAddr);
    }

    /// <summary>
    /// Restores engine state from the current choice point and discards it: <see cref="B"/>
    /// reverts to the previous CP and the stack slots occupied by the discarded CP (plus
    /// any frames above it) are reclaimed. <see cref="Hb"/> is reset to the value saved
    /// when this CP was pushed — i.e., the boundary of the now-current (previous) CP.
    /// </summary>
    public void TrustMe()
    {
        if (_b < 0)
            throw new InvalidOperationException("TrustMe called without an active choice point.");
        int arity = RestoreCommonFromCurrentCp();
        AssignHb((int)_stack[_b + CpHbOffset(arity)].Data);
        int oldB = _b;
        _b = (int)_stack[_b + CpBOffset(arity)].Data;
        _stackTop = oldB;
    }

    /// <summary>Unwinds both trails to the tops the current choice point saved,
    /// and nothing else: the retry/trust that follows still restores the rest.
    /// For a compiled restore that can unwind only the binding trail (the extra
    /// trail's entries restore managed state); the retry finds the tops equal
    /// on re-entry. No-op without a choice point.</summary>
    public void UnwindTrailsToChoicePoint()
    {
        if (_b < 0) return;
        int arity = (int)_stack[_b + CpArityOffset].Data;
        int ctlBase = _b + 1 + arity;
        UnwindTrails((int)_stack[ctlBase + 4].Data, (int)_stack[ctlBase + 5].Data);
    }

    /// <summary>Restores registers, E, CP, trails, and HeapTop from the current CP. Returns
    /// the saved arity. Does not set <see cref="Hb"/> — that differs between Retry and Trust
    /// and is the caller's responsibility.</summary>
    private int RestoreCommonFromCurrentCp()
    {
        int b = _b;
        int arity = (int)_stack[b + CpArityOffset].Data;
        // Args back to register bank: tiny loop, no Span.CopyTo (whose
        // Memmove machinery is slower than the loop for typical arity).
        for (int i = 0; i < arity; i++)
            _registers[i] = _stack[b + CpArg1Offset + i];

        // single Span over the contiguous control-word
        // block so the JIT can elide per-field bounds checks. Mirrors
        // the PushChoicePoint layout.
        int ctlBase = b + 1 + arity;
        Span<Cell> ctl = _stack.AsSpan(ctlBase, 10);
        _e = (int)ctl[0].Data;                     // CpCeOffset
        _cp = (int)ctl[1].Data;                    // CpCpOffset
        int bindingTarget = (int)ctl[4].Data;      // CpBindingTrailOffset
        int extraTarget = (int)ctl[5].Data;        // CpExtraTrailOffset
        UnwindTrails(bindingTarget, extraTarget);

        int heapTop = (int)ctl[6].Data;            // CpHeapTopOffset
        _cellsReclaimed += _heapTop - heapTop;
        _heapTop = heapTop;
        if (_pendingWakeups.Count != 0) DropDeadWakeups();
        if (AttrSweepEnabled) DebugSweepAttrTable("cp_restore");
        // ViewGen is a 60-bit value; read via Payload to strip the RawInt tag.
        CurrentViewGen = ctl[8].Payload;           // CpViewGenOffset
        // Restore the cut barrier in effect when this CP was pushed
        // (i.e. the enclosing predicate's entry barrier). Without this a
        // deep cut in a later clause, reached by backtracking, would
        // read a _b0 left clobbered by an earlier clause's nested Call.
        _b0 = (int)ctl[9].Data;                    // CpB0Offset
        return arity;
    }

    // ----- Cut -----

    /// <summary>
    /// Discards every choice point above <paramref name="barrier"/>, then compacts the
    /// binding and extra trails: entries above the parent CP's saved trail tops that bind
    /// or reference heap cells created after the parent's heap top are dropped (those
    /// cells will be truncated on any outer backtrack, so the trail entries serve no
    /// purpose). For each surviving extra-trail entry the <c>BindingTrailMarker</c> is
    /// adjusted to the compacted binding-trail position so the interleaved unwind from
    /// <see cref="UnwindTrails"/> still processes mutations in the right order.
    ///
    /// <para>If <paramref name="barrier"/> is <c>-1</c>, every remaining CP is discarded
    /// and the trails are fully compacted with parent-heap-top = 0 — i.e. emptied,
    /// since nothing can backtrack past a cut to "no choice point at clause entry".</para>
    /// </summary>
    public void Cut(int barrier)
    {
        Diagnostics.CommitTrace.Note(CellsAllocated,
            Diagnostics.CommitTrace.Kind.Cut, _b, barrier);
        if (barrier < -1)
            throw new ArgumentOutOfRangeException(nameof(barrier));
        // a stale barrier (above current B) means the
        // choice point the cut wanted to commit to has already been
        // popped — typically by a surrounding catch/3 unwinding past
        // the clause-entry snapshot. ISO semantics: cut commits to
        // the most recent *active* CP at clause entry; if that CP is
        // gone, the cut is a no-op. Don't throw.
        if (barrier > _b)
            return;
        if (_b == barrier)
            return;

        // setup_call_cleanup/3: a cut past a registered scope discards it without
        // a backtrack into its cleanup — enqueue the cleanup for the next safe
        // point. Cheap no-op when nothing is registered.
        if (HasCleanupHandlers) FireCleanupsAbove(barrier);

        DropIlChoicePointsAbove(barrier)?.Throw();

        _b = barrier;

        int parentBindingTop, parentExtraTop, parentHeapTop;
        if (_b < 0)
        {
            parentBindingTop = 0;
            parentExtraTop = 0;
            parentHeapTop = 0;
        }
        else
        {
            int arity = (int)_stack[_b + CpArityOffset].Data;
            parentBindingTop = (int)_stack[_b + CpBindingTrailOffset(arity)].Data;
            parentExtraTop = (int)_stack[_b + CpExtraTrailOffset(arity)].Data;
            parentHeapTop = (int)_stack[_b + CpHeapTopOffset(arity)].Data;
        }

        CompactTrails(_b, parentBindingTop, parentExtraTop, parentHeapTop);
        // ADR-061: the trails are compact. A cut that only lowers B may let
        // them grow by as much as they hold now, and by CutCompactSlack at
        // least, before one leaves for this compaction again.
        int kept = _bindingTrailTop + _extraTrailTop;
        _cutCompactAt = kept + Math.Max(CutCompactSlack, kept);
    }

    // The compaction watermark: the barrier and parent tops the last walk
    // was made against, and the tops it left. Staged into the mailbox and
    // adopted back, so a module's walk and the host's continue each other.
    // -2 is no walk yet (a barrier is -1 or a stack index).
    private int _compactBarrier = -2;
    private int _compactParentBinding, _compactParentExtra;
    private int _compactedBinding, _compactedExtra;

    internal int CompactBarrier { get => _compactBarrier; set => _compactBarrier = value; }
    internal int CompactParentBinding { get => _compactParentBinding; set => _compactParentBinding = value; }
    internal int CompactParentExtra { get => _compactParentExtra; set => _compactParentExtra = value; }
    internal int CompactedBinding { get => _compactedBinding; set => _compactedBinding = value; }
    internal int CompactedExtra { get => _compactedExtra; set => _compactedExtra = value; }

    /// <summary>Copies the current <see cref="B0"/> into <c>Y[slot]</c> of the current
    /// environment frame. Used by the WAM <c>get_level</c> instruction to capture the
    /// cut barrier in a permanent variable.
    ///
    /// <para><c>B0</c> is the procedure-entry value of <c>B</c> recorded by every
    /// <c>call</c> / <c>execute</c>. Capturing it at the start of the body (in a Y
    /// slot, so it survives sub-goal calls that overwrite the <c>B0</c> register)
    /// gives the compiler exactly the barrier ISO Prolog's <c>!</c> commits to:
    /// every choice point above the predicate's entry point, including the
    /// predicate's own <c>try_me_else</c> CP and any CPs pushed by sub-goals.</para></summary>
    // The captured cut barrier is a choice-point stack index, not a heap
    // reference — store it as a RawInt control word so the heap GC
    // (ADR-016, conservative stack scan) never mistakes it for a Ref and
    // relocates it. The Cut opcode reads it back with a tag-agnostic
    // (int)Data cast.
    public void GetLevel(int slot) => SetY(slot, Cell.RawInt(_b0));

    /// <summary>ADR-025 — <c>Y[slot] := RawInt(B)</c>: capture the current
    /// choice-point top as the inline-ITE commit barrier. <see cref="GetLevel"/>
    /// captures <c>B0</c>, which any pre-ITE body call resets — cutting to it
    /// pruned a preceding generator's choice points (the helper form never saw
    /// this because the helper CALL re-established B0 at its own entry).</summary>
    public void GetLevelB(int slot) => SetY(slot, Cell.RawInt(_b));

    /// <summary>
    /// Cut back to <see cref="B0"/> — the value of <c>B</c> recorded at the most recent
    /// procedure entry. This is the implicit barrier used by the WAM <c>neck_cut</c>
    /// instruction. The interpreter's <c>call</c> and <c>execute</c> opcodes maintain
    /// <c>B0</c> by writing <c>_b</c> into it before transferring control to the callee.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public void NeckCut()
    {
        // Usually nothing sits above the entry barrier: the test inlines into
        // the caller, and only a cut that prunes pays the call.
        if (_b > _b0)
        {
            Cut(_b0);
            if (_pendingCleanupRefs is not null) FlushCleanupsAfterCut();
        }
    }

    // ADR-061: a hot method's cut to a choice point below B is a store to B
    // when the barrier is at or above _cutQuickFloor and the two trail tops
    // together are at most _cutCompactAt; otherwise it leaves for the cold
    // method's cut (Cut). The trail entries Cut would have dropped stay until
    // a later compaction: sound (they are the ones no backtrack needs) and
    // bounded, since Cut sets _cutCompactAt from what its compaction kept.

    /// <summary>ADR-061: the lowest barrier a cut reaches with nothing for
    /// <see cref="Cut"/> to do but lower B: the top side-stack entry's key
    /// (Cut pops the entries above its barrier) and one above the highest
    /// cleanup handler's level (Cut fires the ones at or above it).</summary>
    [EditorBrowsable(EditorBrowsableState.Never)] public int _cutQuickFloor = -1;

    /// <summary>ADR-061: what the trails may hold before a hot method's cut
    /// leaves for <see cref="Cut"/>, which compacts them.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)] public int _cutCompactAt = CutCompactSlack;

    // The least room a compaction gives the cuts after it. Not more: the
    // entries the cuts leave are written through that much more of the
    // cache. Not much less: each compaction is a transfer to the cold
    // method. (ADR-061, "A cut that only lowers B".)
    private const int CutCompactSlack = 1024;

    // After every pop of the side stack and every change of the cleanup
    // handlers. A push raises the floor at its site. A floor left too high
    // sends every cut to Cut; one left too low skips a prune hook or a
    // cleanup.
    private void ResetCutQuickFloor()
    {
        int floor = _ilCpTop == 0 ? -1 : _ilCpStack[_ilCpTop - 1].Key;
        _cutQuickFloor = Math.Max(floor, CleanupFloor);
    }

    /// <summary>Cut to the barrier captured earlier by <see cref="GetLevel"/>
    /// in <c>Y[slot]</c> — the WAM <c>cut</c> (deep cut) instruction. The
    /// stored barrier is a <see cref="Tag.RawInt"/> control word; read it
    /// back tag-agnostically with <c>(int)Data</c> (the cast ignores the
    /// tag bits above bit 31). Mirrors the bytecode interpreter's
    /// <c>cut</c> opcode so Tier-1 IL can emit deep cut as a single engine
    /// call.</summary>
    public void CutToLevel(int slot)
    {
        Cut((int)GetY(slot).Data);
        if (_pendingCleanupRefs is not null) FlushCleanupsAfterCut();
    }

    /// <summary>The cut of a meta-called <c>!</c>, to the enclosing call's
    /// barrier, as the interpreter's meta-call does it: the cleanups of the
    /// scopes it discards run before the goal after it.</summary>
    public void CutToBarrier(int barrier)
    {
        Cut(barrier);
        if (_pendingCleanupRefs is not null) FlushCleanupsAfterCut();
    }

    /// <summary>The <c>BP</c> (next-alternative) value written by
    /// <see cref="SoftCut"/> to mark an else choice point neutralised. Distinct
    /// from the <c>-1</c> sentinel an IL choice-point frame carries; a real code
    /// address is a non-negative offset, so <c>-2</c> can never collide.</summary>
    public const int SoftCutDeadBp = -2;

    /// <summary>ADR-037 — soft cut. <paramref name="barrier"/> names the else
    /// choice point of an inline <c>( Cond *-> Then ; Else )</c> (captured into a
    /// Y slot by a <c>get_level_b</c> emitted after the <c>try_me_else</c>). Once
    /// <c>Cond</c> succeeds this commits away the <c>Else</c> alternative:
    /// <list type="bullet">
    /// <item>If the else CP is the current top (<c>Cond</c> left no choice point),
    /// it is discarded — cut to its parent, keeping all current bindings — so the
    /// whole <c>*-></c> is deterministic and the top level sees no remaining
    /// alternative (this is what makes <c>time(true)</c> determinate).</item>
    /// <item>If <c>Cond</c> left choice points above the else CP, that frame is a
    /// middle frame and cannot be popped, so it is neutralised — its <c>BP</c>
    /// slot is set to <see cref="SoftCutDeadBp"/>. Backtracking that later reaches
    /// it (after the condition's CPs are exhausted) pops it and keeps
    /// backtracking instead of running <c>Else</c>, so the condition's
    /// non-determinism survives while <c>Else</c> never runs.</item>
    /// </list>
    /// A stale barrier (already popped, e.g. by a surrounding <c>catch/3</c>
    /// unwind) is a no-op, exactly as <see cref="Cut"/> treats one.</summary>
    public void SoftCut(int barrier)
    {
        if (barrier < 0 || barrier > _b)
            return;
        int arity = (int)_stack[barrier + CpArityOffset].Data;
        if (barrier == _b)
        {
            // Else CP is the top → the condition was deterministic → discard it
            // (cut to its parent) so no neutralised-but-present frame lingers.
            // Cut also drops the matching _ilCpStack entry when it is an IL CP.
            Cut((int)_stack[barrier + CpBOffset(arity)].Data);
            return;
        }
        // Middle frame. A Tier-1 inline-ITE else CP carries the IL sentinel BP and
        // is resumed by its delegate (the dead-BP sentinel would be ignored), so
        // neutralise its _ilCpStack entry instead; a Tier-0 else CP is resumed via
        // its BP, so patch that to the dead sentinel.
        if ((int)_stack[barrier + CpBpOffset(arity)].Data == IlChoicePointSentinelBp)
            NeutralizeIlChoicePoint(barrier);
        else
            _stack[barrier + CpBpOffset(arity)] = Cell.RawInt(SoftCutDeadBp);
    }

    /// <summary>ADR-037 — the Tier-1 IL entry point for <c>soft_cut</c>: reads the
    /// barrier stashed in <c>Y[slot]</c> by <c>get_level_b</c> and applies
    /// <see cref="SoftCut(int)"/>. Mirrors <see cref="CutToLevel"/>.</summary>
    public void SoftCutToLevel(int slot) => SoftCut((int)GetY(slot).Data);

    /// <summary>
    /// Single-pass interleaved trail compaction (Warren's algorithm extended to the extra
    /// trail). Both trails are walked in temporal order: for each surviving extra entry,
    /// its <see cref="ExtraTrailEntry.BindingTrailMarker"/> is rewritten to the index it
    /// would occupy in the compacted binding trail, preserving the relative ordering that
    /// <see cref="UnwindTrails"/> relies on.
    /// </summary>
    /// <summary>Whether an AttrModify entry survives the cut's compaction,
    /// which is decided by the attribute RECORD's home and not by the
    /// entry's own field. Named so the one read into managed state that a
    /// module-side compaction would have to reach is visible as such.
    /// </summary>
    private bool AttrModifySurvives(int logIndex, int effectiveFloor,
                                    ref bool diagSaw)
    {
        diagSaw = true;
        return _attrTrailLog[logIndex].Home < effectiveFloor;
    }

    // Takes the dead records off the end of the attribute log. With every
    // entry since a choice point dropped by cuts, backtracking to it unwinds
    // none, so waiting for an unwind kept one record per change for the rest
    // of the query. No entry names a dead record: its index is free to reuse.
    private void TrimDeadAttrLog()
    {
        int count = _attrTrailLog.Count, live = count;
        while (live > 0 && _attrTrailLog[live - 1].Home == int.MinValue) live--;
        if (live < count) _attrTrailLog.RemoveRange(live, count - live);
    }

    // The frame a moved record belongs to follows it.
    private void MovedCatchRecord(in ExtraTrailEntry entry, int to)
    {
        int i = entry.HeapIdx;
        if ((uint)i >= (uint)_catchFrames.Count) return;
        CatchFrame f = _catchFrames[i];
        if (entry.OldValue.Data == CatchTrailPush) f.PushRecord = to;
        else if (entry.OldValue.Data == CatchTrailDeactivate) f.DeactivateRecord = to;
        else return;
        _catchFrames[i] = f;
    }

    private void CompactTrails(int barrier, int parentBindingTop, int parentExtraTop,
                               int parentHeapTop)
    {
        // ADR-035 D5+ — under a debug session the trail is the debugger's history: Set
        // Next Statement's rewind marks index positions in it, and TrailEverything grew it
        // precisely so every binding since any mark can be undone. Cut-time compaction is
        // a pure optimisation (it drops entries no future backtrack could need) and it
        // destroyed that history wholesale — a real program cuts constantly (every Blint
        // clause ends in !), the trail collapsed to a handful of entries, and the marks'
        // saved tops read as "backtracked past" and were purged. Same trade as the pinned
        // Hb: the optimisation stands down while a debugger needs the past.
        if (_trailEverything) return;

        // Where the walk starts. A cut to the same parent, over a trail
        // that only grew since the last walk, starts where that walk
        // stopped: the entries below were judged against the same parent
        // and a surviving entry survives again, so re-reading them buys
        // nothing -- and cost everything, because a backtrackable global
        // write survives every cut, and clp(Z) makes two per propagator and
        // a cut per if-then-else: quadratic in a propagation burst. The
        // watermark keys on the barrier and the parent tops (a choice point
        // pushed later at the same stack address has other tops), and a
        // trail that shrank below the mark (a backtrack between the cuts)
        // starts from the parent again. Starting late can only keep an
        // entry a full walk would drop, which is always sound.
        int startBinding = parentBindingTop, startExtra = parentExtraTop;
        if (barrier == _compactBarrier
            && parentBindingTop == _compactParentBinding
            && parentExtraTop == _compactParentExtra
            && _bindingTrailTop >= _compactedBinding
            && _extraTrailTop >= _compactedExtra)
        {
            startBinding = _compactedBinding;
            startExtra = _compactedExtra;
        }

        // I5 — fast no-op cut: when nothing was trailed since the start
        // both tops already equal it, so both compaction walks are empty
        // and — since the trail only grows between CPs — no catch-frame
        // snapshot can sit above the (unchanged) top. The whole body is a
        // no-op, including the O(_catchFrames) snapshot-clip loop that
        // otherwise runs on every cut (deep catch nesting made every
        // deterministic cut pay O(catch frames) for nothing).
        if (startBinding == _bindingTrailTop && startExtra == _extraTrailTop)
            return;
        Diagnostics.CompactCensus.NoteWalk();
        int beforeExtra = _extraTrailTop, beforeBind = _bindingTrailTop;
        bool diagReadLog = false, diagWroteLog = false,
             diagDroppedRecord = false, diagClippedFrame = false;
        bool orphaned = false;

        // A cut's "young entry" drop reasons about backtracking: anything
        // above the parent CP's heap top is truncated by any outer
        // backtrack, so restoring it is moot. But an active catch frame is
        // a second unwind consumer: its throw truncates the heap only to
        // its SnapHeapTop, and every mutation of an older cell / attvar
        // made inside the guarded goal must still be restored then. With
        // no parent CP at all (barrier -1 → parentHeapTop 0) the old rule
        // emptied the trails wholesale while a catch frame was live —
        // clpz's with_local_attributes (mutate attrs → throw to undo) then
        // found nothing to undo, leaving every fd variable's attribute
        // pointing at heap the throw had truncated (the send_more_money
        // phantom-functor crash). Raise the survival floor to the highest
        // active frame's snapshot: entries whose target is below it must
        // survive for that frame's unwind.
        // The frames' snapshots grow with their index (a frame is pushed at
        // the current tops, and whatever lowers a top below a snapshot
        // removes or clips that frame), so the highest active frame has the
        // highest heap snapshot and the walk stops there.
        int effectiveFloor = parentHeapTop;
        for (int fi = _catchFrames.Count - 1; fi >= 0; fi--)
        {
            CatchFrame cf = _catchFrames[fi];
            if (!cf.Active) continue;
            if (cf.SnapHeapTop > effectiveFloor) effectiveFloor = cf.SnapHeapTop;
            break;
        }

        int bindingRead = startBinding;
        int bindingWrite = startBinding;
        int extraRead = startExtra;
        int extraWrite = startExtra;

        while (extraRead < _extraTrailTop)
        {
            var entry = _extraTrail[extraRead];
            int marker = entry.BindingTrailMarker;

            // Compact all binding entries that came before this extra entry.
            int stop = marker < _bindingTrailTop ? marker : _bindingTrailTop;
            while (bindingRead < stop)
            {
                int idx = _bindingTrail[bindingRead];
                if (idx < effectiveFloor)
                    _bindingTrail[bindingWrite++] = idx;
                bindingRead++;
            }

            // Decide whether this entry must survive the cut's compaction.
            // The "young heap cell" drop rule keeps an entry only when it
            // references a cell that pre-dates the parent CP's heap top
            // (younger cells are truncated on any outer backtrack, so the
            // entry would serve no purpose). But `entry.HeapIdx` only is a
            // heap address for ValueChange; the other kinds overload it:
            //   - AttrModify: HeapIdx indexes _attrTrailLog, not the heap.
            //     The drop rule must test the attribute variable's home —
            //     a young attvar is reclaimed on backtrack (its record
            //     restore is moot), but an old attvar's record restore is
            //     still required. Testing HeapIdx (a monotonic log counter)
            //     against parentHeapTop is meaningless and, once the log
            //     outgrows the heap top, wrongly drops live old-attvar
            //     entries — breaking the restore chain so the record ends
            //     up pointing at a reclaimed term (donald: fd(Dom, _)).
            //   - RationalAlloc: HeapIdx is the rational table size before the
            //     allocation, also not a heap address. The table is a side
            //     table reclaimed only by these entries (nothing else trims
            //     it), so — like CatchFrame — the entry must always survive: a
            //     plain backtrack to an ancestor trims every rational allocated
            //     since, and the cut must keep that behaviour intact. Dropping
            //     it on the bogus `tableSize < parentHeapTop` test leaks table
            //     slots and can reuse an id under a surviving reference.
            //     BigIntAlloc has no producer since ADR-064 and keeps the rule.
            //   - CatchFrame: control state, not a heap cell — always keep.
            bool survives = entry.Type switch
            {
                TrailType.CatchFrame => entry.OldValue.Data != CatchTrailReclaimed,
                TrailType.BigIntAlloc => true,
                TrailType.RationalAlloc => true,
                // External-state restore (b_setval): HeapIdx indexes the
                // external trail log, not the heap — a backtrack to an ancestor
                // above the cut must still restore the host-level value.
                TrailType.MutableSet => true,
                TrailType.AttrModify => AttrModifySurvives(entry.HeapIdx,
                                                          effectiveFloor,
                                                          ref diagReadLog),
                _ => entry.HeapIdx < effectiveFloor,
            };
            if (survives)
            {
                entry.BindingTrailMarker = bindingWrite;
                if (entry.Type == TrailType.CatchFrame && extraWrite != extraRead)
                    MovedCatchRecord(entry, extraWrite);
                _extraTrail[extraWrite++] = entry;
            }
            else if (AttrRecordTotal > 0 && entry.Type == TrailType.ValueChange)
            {
                diagDroppedRecord |= DropDeadAttrRecord(entry.HeapIdx);
            }
            else if (entry.Type == TrailType.AttrModify)
            {
                // The dropped entry was the only reference into its side-log
                // record; without this the record is orphaned — positional
                // unwind truncation never reaches it in cut-only (CP-free)
                // runs, and the GC roots its Home/OldValue forever. A lazy
                // phrase_from_file retained its entire consumed input through
                // exactly these orphans (one per chunk, via the frozen tail's
                // old attribute). Dead records are skipped by mark/relocate
                // and reclaimed by TrimDeadAttrLog once no live one is above.
                if ((uint)entry.HeapIdx < (uint)_attrTrailLog.Count)
                {
                    diagWroteLog = true;
                    _attrTrailLog[entry.HeapIdx] = (int.MinValue, 0, 0);
                    AttrLogMirrorSet(entry.HeapIdx, int.MinValue);
                    orphaned = true;
                }
            }
            extraRead++;
        }

        // Any binding entries left after the last extra entry.
        while (bindingRead < _bindingTrailTop)
        {
            int idx = _bindingTrail[bindingRead];
            if (idx < effectiveFloor)
                _bindingTrail[bindingWrite++] = idx;
            bindingRead++;
        }

        if (orphaned) TrimDeadAttrLog();
        Diagnostics.CompactCensus.NoteVisited(
            (beforeExtra - startExtra) + (beforeBind - startBinding));
        _bindingTrailTop = bindingWrite;
        _extraTrailTop = extraWrite;
        _compactBarrier = barrier;
        _compactParentBinding = parentBindingTop;
        _compactParentExtra = parentExtraTop;
        _compactedBinding = bindingWrite;
        _compactedExtra = extraWrite;

        // catch frames captured snapshots of the trail
        // tops at push time. The compaction above just dropped some
        // entries from above each snapshot — those entries no longer
        // exist, so the snapshot's position is stale. Clip any
        // snapshot that points past the new top back down to it; on
        // throw, UnwindToCatchFrame's UnwindTrails(snap) won't ask
        // to roll back to a non-existent trail position.
        // From the top down, for the order above: the first frame with
        // nothing to clip has nothing to clip below it either.
        for (int i = _catchFrames.Count - 1; i >= 0; i--)
        {
            CatchFrame f = _catchFrames[i];
            bool changed = false;
            if (f.SnapBindingTrailTop > _bindingTrailTop)
            {
                f.SnapBindingTrailTop = _bindingTrailTop;
                changed = true;
            }
            if (f.SnapExtraTrailTop > _extraTrailTop)
            {
                f.SnapExtraTrailTop = _extraTrailTop;
                changed = true;
            }
            if (!changed) break;
            _catchFrames[i] = f;
            diagClippedFrame = true;
        }
        Diagnostics.CompactCensus.NoteReach(diagReadLog, diagWroteLog,
                                            diagDroppedRecord, diagClippedFrame);
        Diagnostics.CompactCensus.NoteDropped(
            _extraTrailTop != beforeExtra || _bindingTrailTop != beforeBind);
    }

}
