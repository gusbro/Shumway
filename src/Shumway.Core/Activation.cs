using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Shumway.Core;

/// <summary>
/// The per-query WAM machine — the execution context for a single Prolog
/// computation: heap, stack, registers, trails, choice points, and the engine
/// bookkeeping (E/B/P/CP/HB) defined by the WAM. Born at every query setup and
/// alive exactly as long as its solution enumeration; the durable Prolog
/// instance (dynamic store, compiled code space, consult history) is the
/// embedding layer's <c>PrologEngine</c>.
///
/// Activations are single-threaded internally (no locks on hot paths) and
/// thread-agile (no <c>[ThreadStatic]</c> state) — see ADR-001. Several can
/// coexist in a process — even over one database — and share the global
/// <see cref="AtomTable"/> and <see cref="FunctorTable"/>.
///
/// The type spans several partial files: this one holds the storage substrate
/// (ADR-001/004/005) and capacity management; Activation.Frames.cs the
/// environment / choice-point / catch frames and cut; Activation.UnifyOps.cs
/// the register-level unify entry points and compound construction;
/// Activation.Terms.cs the value tables, <see cref="Deref"/>,
/// <see cref="Bind"/> (HB check, young-to-old rule) and the
/// <see cref="Unify"/> core; Activation.Tier1.cs the Tier-1 IL support
/// (functor address map, IL choice points, guard stacks); and
/// Engine.HeapGc.cs the ADR-016 heap collector.
/// </summary>
public sealed partial class Activation
{
    private readonly ActivationConfig _config;

    // The fields below that are public and hidden from completion are the
    // machine state compiled code reads and writes in place (ADR-058): a call
    // per access is what inlining the choice point removes, and persisted IL
    // sees public members only. Reserved for generated code: a write from
    // anywhere else breaks invariants nothing checks.

    // ----- Heap -----
    [EditorBrowsable(EditorBrowsableState.Never)] public Cell[] _heap;
    [EditorBrowsable(EditorBrowsableState.Never)] public int _heapTop;
    [EditorBrowsable(EditorBrowsableState.Never)] public int _hb;

    // Cells the heap top was lowered past and the count keeps: CellsAllocated,
    // the deterministic metric, is this plus _heapTop. Every site that lowers
    // _heapTop adds the span it drops — except one giving back cells it just
    // took (MakeBigIntProduct), which the metric must not count. Allocation
    // itself only raises _heapTop, so the hot path keeps no counter.
    [EditorBrowsable(EditorBrowsableState.Never)] public long _cellsReclaimed;

    // ----- Stack (storage only in this phase; no frame operations yet) -----
    [EditorBrowsable(EditorBrowsableState.Never)] public Cell[] _stack;

    // ----- Registers -----
    [EditorBrowsable(EditorBrowsableState.Never)] public Cell[] _registers;

    // ----- Trails -----
    [EditorBrowsable(EditorBrowsableState.Never)] public int[] _bindingTrail;
    [EditorBrowsable(EditorBrowsableState.Never)] public int _bindingTrailTop;

    private ExtraTrailEntry[] _extraTrail;

    // ----- Per-engine auxiliary value tables (ADR-002; big integers are heap
    // blocks since ADR-064) -----
    private readonly List<Rational> _rationalTable = new();
    private readonly List<object?> _foreignTable = new();

    /// <summary>The <c>prefer_rationals</c> prolog_flag snapshot for this
    /// activation (ADR-039): when true, <c>/</c> on two integers yields an
    /// exact rational. Set at query setup from the engine's flag; read on the
    /// arithmetic path. A plain field — activation state is serialized per
    /// thread, so no ThreadStatic (engines stay thread-agile).</summary>
    public bool PreferRationals { get; set; }

    /// <summary>Under <c>arity_compat</c> with <c>arithmetic_errors</c> at
    /// <c>err</c>: an arithmetic evaluation that raises answers the atom
    /// <c>err</c> instead, so <c>is/2</c> binds it and a comparison fails.
    /// Read only once an evaluation has raised.</summary>
    public bool ArithmeticAnswersErr { get; set; }

    /// <summary>Whether the query runs under arity_compat: an expression
    /// evaluated as a term reads <c>mod</c>, <c>log</c>, <c>ln</c> as the mode
    /// does, and a <c>!</c> in a condition of a called goal cuts to the call.
    /// Code compiled under the mode has both in its instructions already.</summary>
    public bool ArityArithmetic { get; set; }

    // ----- Attributed-variable storage -----
    // Maps the heap home index of an attributed variable to its
    // attribute record — itself a map from a module's atom id to the
    // heap index of that module's attribute value. An ATTVAR cell's
    // payload is its home index (like a self-REF), which is also its
    // key here, so a bare ATTVAR cell is fully self-describing.
    // Backtracking reverts the ATTVAR cell to a plain REF (via the
    // ValueChange trail); the orphaned record is left in place and is
    // overwritten outright if the heap slot is later reused.
    // Written only through the AttrStore funnel below (Activation.Attrs.cs).
    // Named with the underscore-store suffix so a direct use reads as the
    // exception it is: the funnel exists so a derived view -- today the
    // GC's scan, tomorrow a linear-memory mirror the wasm tier can read --
    // can be kept in step from one place per mutation. Handing out the inner
    // record would defeat that, so the funnel never returns it.
    private readonly Dictionary<int, Dictionary<int, int>> _attrStore = new();
    // Side log for AttrModify trail entries: each records (attvar home
    // index, module id, previous value heap index — or -1 when the
    // module was absent). ExtraTrailEntry.HeapIdx indexes into this list.
    private readonly List<(int Home, int Module, int OldValue)> _attrTrailLog = new();

    // ----- attributed-variable unify-hook wakeups -----
    // When an attributed variable is bound, one wakeup per attribute
    // module is queued here: (module atom id, heap index of that
    // module's attribute value, heap index of the term the variable
    // was bound to). The interpreter drains the queue at the next goal
    // boundary and runs verify_attributes/4 for each entry; a hook
    // failure fails the triggering unification. The queue is transient
    // — not trailed — because it is consumed before the next goal and
    // cleared outright on backtracking.
    [EditorBrowsable(EditorBrowsableState.Never)] public WakeQueue _pendingWakeups;   // Tier-1 IL reads its count in place

    // catch/3 scopes, innermost last. Pushed by '$catch_begin', deactivated
    // by '$catch_end'; both operations are recorded on the extra trail
    // (TrailType.CatchFrame) so backtracking restores the stack. The throw
    // handler walks it from the top to find a matching catcher.
    private readonly List<CatchFrame> _catchFrames = new();
    // Where to start looking for the top-most active catch frame. Only ever
    // an upper bound: too high costs a few steps and never a wrong answer, so
    // nothing's correctness depends on it. It exists because a frame is never
    // popped, only marked inactive, so a scan from the top walks every frame
    // an ascent already closed -- 100,000 nested catch/3 spent n(n+1)/2 steps
    // there. Anything that activates a frame raises it; only deactivating
    // lowers it.
    private int _catchScanFrom = -1;
    // The highest active catch frame, exact, -1 for none; with the frames'
    // ActiveBelow, what lets a wasm staging read the catch floor without a
    // walk of the frames. Exact unlike the scan's start: the floor is read
    // from it.
    private int _topActiveCatch = -1;

    // ----- pooled scratch for the embedding layer's term
    // walkers (Materializer — findall runs it once per solution). Cleared on
    // use rather than allocated per call. The depth counter guards
    // re-entrancy: only the outermost walk uses the pooled instance; a nested
    // walk (e.g. a findall nested inside another findall's collect) allocates
    // a fresh one. Engines are single-threaded internally, so no
    // synchronisation is needed.
    //
    // TermReader's own scratch (its work / result stacks and
    // cycle set) moved to a per-thread pool inside TermReader when its walk
    // was made fully iterative, so the former TermWalkScratchSet /
    // TermWalkDepth fields are gone.
    public Dictionary<string, int>? MaterializeScratchMap;
    public int MaterializeDepth;
    // pooled scratch for the heap-to-heap copy_term/2
    // (HeapTermCopy): the source-var→copy-var and source-struct→copy-cell
    // identity maps, cleared on use. Same clear-on-use + depth-guard discipline
    // as the walkers above.
    public Dictionary<int, Cell>? CopyVarScratch;
    public Dictionary<int, Cell>? CopyStructScratch;
    public int CopyTermDepth;
    // Pooled scratch for copying a solution off the heap (the host's
    // SolutionBuffer): the var and block identity maps and the work stack,
    // cleared on use. Copies never nest, so no depth guard is needed.
    public AddressMap? SolutionCopyVars;
    public AddressMap? SolutionCopyBlocks;
    public List<(Cell Value, int Addr, int Dest)>? SolutionCopyWork;
    // Pooled scratch for the image of a fact asserted at run time
    // (TermImageCopier): the var and block maps, the blocks on the path from
    // the root, the work stack and the cells; cleared on use.
    public AddressMap? ImageCopyVars;
    public AddressMap? ImageCopyBlocks;
    public HashSet<int>? ImageCopyActive;
    public List<(Cell Value, int Addr, int Dest)>? ImageCopyWork;
    public Cell[]? ImageCopyCells;
    // And for bagof/setof's witness key, built before the copy.
    public HashSet<int>? SolutionKeyPath;
    public List<(Cell Cell, char Close, int PathAddr)>? SolutionKeyWork;
    public System.Text.StringBuilder? SolutionKeyText;

    /// <summary>The solutions of the findall/bagof/setof calls in progress,
    /// innermost last, and the innermost one's at hand. A caught throw drops the
    /// calls its guarded goal opened (<see cref="UnwindToCatchFrame"/>).</summary>
    private List<SolutionBuffer>? _allSolutions;
    private SolutionBuffer? _topSolutions;

    /// <summary>The solution buffer of the innermost findall/bagof/setof call in
    /// progress, or null.</summary>
    public SolutionBuffer? TopSolutions => _topSolutions;

    public int SolutionsInProgress => _allSolutions?.Count ?? 0;

    /// <summary>How many solution buffers were opened on the host. A call
    /// a WebAssembly module collects by itself opens none.</summary>
    public static long SolutionBuffersPushed;

    public void PushSolutions(SolutionBuffer buffer)
    {
        SolutionBuffersPushed++;
        (_allSolutions ??= new List<SolutionBuffer>()).Add(buffer);
        if (_memoryLimit > 0) buffer.ChargedTo = this;
        _topSolutions = buffer;
    }

    public SolutionBuffer PopSolutions()
    {
        var buffer = PopSolutionsStillCounted();
        if (_memoryLimit > 0) buffer.ChargedTo = null;
        return buffer;
    }

    /// <summary>As <see cref="PopSolutions"/> for a buffer that is still read:
    /// <see cref="MemoryLimit"/> counts it until <see
    /// cref="SolutionBuffer.Release"/>.</summary>
    public SolutionBuffer PopSolutionsStillCounted()
    {
        var buffer = _topSolutions
            ?? throw new InvalidOperationException("No findall/bagof/setof call is collecting.");
        _allSolutions!.RemoveAt(_allSolutions.Count - 1);
        _topSolutions = _allSolutions.Count > 0 ? _allSolutions[^1] : null;
        return buffer;
    }

    // A buffer a findall call collected and gave back, for the next call.
    private SolutionBuffer? _spareSolutions;

    /// <summary>An empty solution buffer: the one the last findall call gave
    /// back, or a new one.</summary>
    public SolutionBuffer NewSolutions()
    {
        var buffer = _spareSolutions ?? new SolutionBuffer();
        _spareSolutions = null;
        return buffer;
    }

    /// <summary>Takes back a buffer whose solutions are on the heap and that
    /// nothing else holds, for <see cref="NewSolutions"/>.</summary>
    public void RecycleSolutions(SolutionBuffer buffer)
    {
        buffer.Reset();
        _spareSolutions = buffer;
    }

    // pooled scratch for the iterative structural-compare walk
    // (==/2, \==/2). The work-stack holds cell pairs still to compare; the
    // visited set holds (aAddr,bAddr) structure-pairs already in progress so a
    // cyclic term terminates co-inductively instead of overflowing the C# stack
    // (an uncatchable crash). Cleared on use; the walk is self-contained (never
    // recurses back into AreStructurallyEqual) so no depth guard is needed.
    private List<Cell>? _structEqStack;
    private HashSet<long>? _structEqVisited;
    // the same, for the ordered standard-order comparison
    // (compare/3, @</2 …, sort/2, keysort/2). Public so the Builtins-assembly
    // StandardOrderComparator can pool them; a separate pair from the ==/2 one
    // so a comparator callback and an ==/2 can't alias, and the ordered walk
    // keeps its own step budget.
    public List<Cell>? CompareStack;
    public HashSet<long>? CompareVisited;

    [EditorBrowsable(EditorBrowsableState.Never)] public int _stackTop;
    [EditorBrowsable(EditorBrowsableState.Never)] public int _extraTrailTop;

    /// <summary>Output sink the I/O builtins (<c>write/1</c>, <c>nl/0</c>,
    /// <c>writeln/1</c>) write into. Defaults to <see cref="Console.Out"/>;
    /// embedding callers can swap in a <see cref="System.IO.StringWriter"/>
    /// or another sink for testing or for capturing program output.</summary>
    public System.IO.TextWriter Out { get; set; } = Console.Out;

    /// <summary>Opaque back-reference to the embedding-layer object that owns
    /// this engine (typically a <c>PrologEngine</c>). Activation itself doesn't
    /// touch the value — it's read by meta-builtins like <c>findall/3</c>
    /// that need to spawn a peer engine to run a sub-query. The Core layer
    /// stays free of any embedding-layer types by keeping this typed as
    /// <see cref="object"/>; callers downcast at the use site.</summary>
    public object? Host { get; set; }

    /// <summary>The host's record of the program this activation runs (its
    /// address map and what the host derives from it), set when the host links
    /// it; opaque here, as <see cref="Host"/> is. A query nested in this one
    /// links a program of its own, so the host's current one need not be this
    /// one's.</summary>
    public object? HostProgram { get; set; }

    /// <summary>Set by the host: whether compiled code (Tier-1) may run for this
    /// activation. Compiled code counts no inferences, so <c>time/1</c> then
    /// reports none and <c>statistics(inferences, _)</c> counts its own call.</summary>
    public Func<bool>? CompiledCodeActive { get; set; }

    /// <summary>Operator-lookup view used by the renderer to decide whether
    /// a compound should print in operator form (<c>a + b</c>) or
    /// canonical form (<c>+(a, b)</c>). Set by the embedding layer; left
    /// <c>null</c> means "no operator-form rendering, always canonical".</summary>
    public IOperatorLookup? Operators { get; set; }

    /// <summary>The attached debug session (ADR-035), or <c>null</c> when the
    /// activation is not being debugged or traced — the overwhelmingly common
    /// case. The Tier-0 interpreter raises the four Prolog ports (call, exit,
    /// redo, fail) on it as it runs. When null, each port site costs one
    /// predicted-not-taken null test and nothing else, so a release run pays
    /// no measurable price for the seam.</summary>
    public IDebugSession? Debug { get => _debug; set => _debug = value; }
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)] public IDebugSession? _debug;

    /// <summary>ADR-035 — whether last-call optimisation is in effect for the
    /// <see cref="Opcode.DebugLastCall"/> sites this activation runs. True (the
    /// default) makes them behave exactly as the <c>deallocate; execute</c> pair
    /// they replaced; false keeps the caller's frame alive across its final
    /// goal, so every predicate has a real exit port and a real frame to read
    /// variables from — at the cost of a control stack that grows with the
    /// logical call depth.
    ///
    /// <para>Only code compiled under <c>compile_mode=debug</c> carries
    /// <c>debug_lastcall</c> at all, so this is inert for release code. It is
    /// read per dispatch rather than baked in, which is what lets a debugger
    /// flip it mid-session.</para></summary>
    public bool LastCallOptimisation { get; set; } = true;

    /// <summary>ADR-035 — for each program address whose opcode byte has been
    /// patched to <see cref="Opcode.Break"/>, the byte that was there. Owned by
    /// the debug service (which does the patching) and shared by reference — which is
    /// what lets a breakpoint armed while this query is already running be decoded by
    /// it. Null only when there is no debug session at all; an empty table is not the
    /// same thing as no table, because the next port may fill it.</summary>
    public IReadOnlyDictionary<int, byte>? BreakpointOriginals { get; set; }

    /// <summary>ADR-035 — the opcode a <see cref="Opcode.Break"/> byte at
    /// <paramref name="pc"/> is standing in for. A Break with no table entry means
    /// the code and the breakpoint table have gone out of step, which would send
    /// the interpreter off a cliff — so it fails loudly instead. It should never happen:
    /// the debug service always un-patches the buffer this activation actually runs, so a
    /// removed breakpoint's Break byte is gone from the live buffer, not merely from a stale
    /// copy of the table.</summary>
    public byte BreakpointOriginalAt(int pc)
    {
        if (BreakpointOriginals is not null
            && BreakpointOriginals.TryGetValue(pc, out byte original))
            return original;
        throw new InvalidOperationException(
            $"break opcode at PC=0x{pc:X4} with no breakpoint recorded — "
            + "the code space and the breakpoint table are out of step.");
    }

    // ----- Capacity management -----

    private void EnsureHeapCapacity(int extra)
    {
        if (Profiler.Enabled)
        {
            int before = _heap.Length;
            GrowIfNeeded(ref _heap, _heapTop, extra, _config.MaxHeapSize, "heap");
            if (_heap.Length != before)
            {
                var (cps, floor) = DiagnoseCpFloor();
                System.Console.Error.WriteLine(
                    $"[heapgrow] cap={_heap.Length:N0} heapTop={_heapTop:N0} "
                    + $"cps={cps} bottomCpHeapTop={floor:N0} trappedAboveFloor={_heapTop - floor:N0}");
            }
            return;
        }
        GrowIfNeeded(ref _heap, _heapTop, extra, _config.MaxHeapSize, "heap");
    }

    /// <summary>Diagnostic — walks the choice-point chain and returns the
    /// count of live CPs and the saved <c>HeapTop</c> of the oldest
    /// (bottom-most) one. Backtracking can never reclaim heap below that
    /// floor without failing the whole query, so a low, stable floor while
    /// <see cref="HeapTop"/> balloons signals heap garbage pinned by a
    /// long-lived choice point.</summary>
    private (int Count, int BottomHeapTop) DiagnoseCpFloor()
    {
        int b = _b;
        int count = 0;
        int floor = _heapTop;
        while (b >= 0)
        {
            int arity = (int)_stack[b + CpArityOffset].Data;
            floor = (int)_stack[b + CpHeapTopOffset(arity)].Data;
            count++;
            int prevB = (int)_stack[b + CpBOffset(arity)].Data;
            if (prevB == b) break;
            b = prevB;
        }
        return (count, floor);
    }

    // each wrapper carries the fast capacity compare inline
    // (the AllocateHeap pattern at the top of this file) so the per-push
    // cost at every TrailBinding / PushChoicePoint / Allocate / extra-trail
    // write is one compare + predicted-not-taken branch. GrowIfNeeded's
    // while loop made it non-inlinable, so before this every capacity
    // check was a real call.
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void EnsureStackCapacity(int extra)
    {
        if (_stackTop + extra > _stack.Length)
            GrowIfNeeded(ref _stack, _stackTop, extra, _config.MaxStackSize, "stack");
    }

    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    private void EnsureBindingTrailCapacity(int extra)
    {
        if (_bindingTrailTop + extra > _bindingTrail.Length)
            // The fields are read here and not there: with the shorter call the
            // JIT lays the bindings inlined around it out worse.
            GrowBindingTrail(ref _bindingTrail, _bindingTrailTop, extra, _config.MaxBindingTrailSize, "binding trail");
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void EnsureExtraTrailCapacity(int extra)
    {
        if (_extraTrailTop + extra > _extraTrail.Length)
            GrowExtraTrail(ref _extraTrail, _extraTrailTop, extra, _config.MaxExtraTrailSize, "extra trail");
    }

    /// <summary>Which buffer last raised resource_error(memory). The ISO
    /// term says only "memory", which is right for a program and useless
    /// for finding out why an engine ran out where another did not.
    /// Diagnostic: last writer wins, no synchronisation.</summary>
    public static string? LastExhausted;

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void GrowIfNeeded<T>(ref T[] buffer, int top, int extra, int maxSize, string name)
    {
        long required = (long)top + extra;
        if (required <= buffer.Length) return;

        long newSize = buffer.Length;
        while (newSize < required) newSize *= 2;
        // Exhaustion is a catchable resource_error(memory), not a .NET
        // exception: catch/3's unwind resets the tops, after which the
        // engine is fully usable (the guard runs before any mutation, so
        // nothing is half-done). length(L, 2_000_000_000) inside catch/3
        // must leave the query alive.
        if (maxSize > 0 && newSize > maxSize)
        {
            if (required > maxSize) throw MemoryExhausted(name);
            newSize = maxSize;
        }
        if (_memoryLimit > 0)
        {
            long allowed = LengthAllowed(buffer.Length, Unsafe.SizeOf<T>());
            if (required > allowed) throw MemoryExhausted(name);
            newSize = SizeUnderLimit(required, newSize, allowed);
        }
        if (newSize > int.MaxValue) throw MemoryExhausted(name);
        Profiler.Realloc(name, (long)newSize * Unsafe.SizeOf<T>());
        // A machine that cannot hold the doubled buffer raises .NET's OOM
        // from the resize itself, long before the int.MaxValue guard — the
        // buffer is untouched (Resize allocates before copying), so it maps
        // to the same catchable, fully-recoverable resource_error. This is
        // what makes length(L,L)'s enumeration end in the ISO-sanctioned
        // outcome on any machine, not only ones with 16 GB to burn.
        try { Array.Resize(ref buffer, (int)newSize); }
        catch (OutOfMemoryException) { throw MemoryExhausted(name); }
        if (_memoryLimit > 0) CollectBeforeTheLimit();
    }

    // ----- Internal / test hooks -----

    /// <summary>Sets <see cref="Hb"/>, the heap-top boundary used by the
    /// young-to-old binding rule. Setting <c>Hb</c> equal to the current
    /// <see cref="HeapTop"/> makes every existing heap cell look "old", so any
    /// subsequent binding to an existing variable will be trailed — useful
    /// when a builtin performs a trial unification and needs the bindings to
    /// be reversible via <see cref="UnwindTrails"/>.</summary>
    public void SetHb(int hb)
    {
        // Pinned mode (TrailEverything): the value is irrelevant — everything trails
        // whatever Hb says — and a caller restoring a saved Hb of int.MaxValue must not
        // trip the range check.
        if (_trailEverything) { _hb = int.MaxValue; return; }
        if (hb < 0 || hb > _heapTop) throw new ArgumentOutOfRangeException(nameof(hb));
        _hb = hb;
    }

    /// <summary>Backwards-compatible alias for <see cref="SetHb"/>, retained
    /// for the test code that referenced it before <c>SetHb</c> became
    /// public.</summary>
    internal void SetHbForTesting(int hb) => SetHb(hb);

    /// <summary>Shrinks (or grows back) the heap-top to <paramref name="newTop"/>.
    /// Builtins that perform a trial allocation and want to release the
    /// heap range on rollback use this together with <see cref="UnwindTrails"/>.
    /// Growing past the current top is rejected — cells beyond the top are
    /// not initialised, and growing here would expose them.</summary>
    public void SetHeapTop(int newTop)
    {
        if (newTop < 0 || newTop > _heapTop)
            throw new ArgumentOutOfRangeException(nameof(newTop),
                $"newTop {newTop} must be in [0, {_heapTop}].");
        _cellsReclaimed += _heapTop - newTop;
        _heapTop = newTop;
        // A trial unification that queued wakes and was rolled back.
        if (_pendingWakeups.Count != 0) DropDeadWakeups();
    }

    /// <summary><c>==/2</c> on two cells, for compiled code that has them
    /// already (two Y slots): a variable, an atom or a small integer, one
    /// dereference away, is decided here; anything else by
    /// <see cref="AreRegistersIdentical"/>'s rule, out of line.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public bool AreCellsIdentical(Cell a, Cell b)
    {
        Cell x = a, y = b;
        if (x.Tag == Tag.Ref)
        {
            Cell h = _heap[x.AsHeapIndex];
            if (h.Tag == Tag.Ref) { if (h != x) return AreCellsIdenticalSlow(a, b); }
            else if (h.Tag is Tag.Atom or Tag.Int) x = h;
            else return AreCellsIdenticalSlow(a, b);
        }
        else if (x.Tag is not (Tag.Atom or Tag.Int)) return AreCellsIdenticalSlow(a, b);
        if (y.Tag == Tag.Ref)
        {
            Cell h = _heap[y.AsHeapIndex];
            if (h.Tag == Tag.Ref) { if (h != y) return AreCellsIdenticalSlow(a, b); }
            else if (h.Tag is Tag.Atom or Tag.Int) y = h;
            else return AreCellsIdenticalSlow(a, b);
        }
        else if (y.Tag is not (Tag.Atom or Tag.Int)) return AreCellsIdenticalSlow(a, b);
        return x == y;
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private bool AreCellsIdenticalSlow(Cell a0, Cell b0)
    {
        Cell a = ResolveForStructuralCompare(a0);
        Cell b = ResolveForStructuralCompare(b0);
        if (a == b) return true;
        if (a.Tag is Tag.Ref or Tag.Atom or Tag.Int
            || b.Tag is Tag.Ref or Tag.Atom or Tag.Int) return false;
        return AreStructurallyEqual(a, b);
    }

    /// <summary><c>==/2</c> on two argument registers, for compiled code that
    /// calls it without the builtin dispatch. Once resolved, a variable, an
    /// atom or a small integer is its cell, so a pair with one of them on
    /// either side is decided by the cells; anything else takes
    /// <see cref="AreStructurallyEqual"/>.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.FixedInline)]
    public bool AreRegistersIdentical(int r0, int r1)
    {
        Cell a = ResolveForStructuralCompare(_registers[r0]);
        Cell b = ResolveForStructuralCompare(_registers[r1]);
        if (a == b) return true;
        if (a.Tag is Tag.Ref or Tag.Atom or Tag.Int
            || b.Tag is Tag.Ref or Tag.Atom or Tag.Int) return false;
        return AreStructurallyEqual(a, b);
    }

    /// <summary>Returns true if the two cells are structurally identical — same
    /// shape, same atom/integer values, same variable identities (an unbound
    /// REF is equal to another unbound REF only when they point at the same
    /// heap cell). Used by <c>==/2</c> and <c>\==/2</c>: unlike unification,
    /// this never binds anything.</summary>
    public bool AreStructurallyEqual(Cell a, Cell b)
    {
        // Resolve each cell: follow REFs to their dereference target, and
        // keep the dereferenced REF (a Cell.Ref pointing at the final heap
        // address) when the chain terminates at an unbound variable. This
        // lets two unbound vars compare equal iff they're the same heap cell.
        a = ResolveForStructuralCompare(a);
        b = ResolveForStructuralCompare(b);

        // A PSTR and a cons cell can denote the same list, so the tag test
        // cannot decide the pair — descend instead. (This is why `X = "abc",
        // Y = [97,98,99], X = Y` succeeded and `X == Y` then said false.)
        if (IsListLike(a) && IsListLike(b)) return StructuralCompareIterative(a, b);
        if (a.Tag != b.Tag) return false;
        switch (a.Tag)
        {
            // Leaves: compared inline, no descent. This is the common == case
            // (two vars, two atoms, two ints) and pays nothing for the
            // iterative machinery below.
            case Tag.Ref: return a.AsHeapIndex == b.AsHeapIndex;
            case Tag.Atom: return a.AsAtomId == b.AsAtomId;
            case Tag.Int: return a.AsInt == b.AsInt;
            case Tag.Float:
                return Cell.DecodeFloat(a, _heap[a.FloatPairedIndex])
                    == Cell.DecodeFloat(b, _heap[b.FloatPairedIndex]);
            case Tag.Functor: return a.AsFunctorId == b.AsFunctorId;
            // Foreign cells: identity via the underlying .NET
            // reference. Two foreign cells are == iff their boxed payloads are
            // reference-equal.
            case Tag.Foreign:
                return ReferenceEquals(
                    _foreignTable[a.AsForeignId], _foreignTable[b.AsForeignId]);
            case Tag.BigInt:
                return BigIntEquals(a, b);
            case Tag.Rational:
                return _rationalTable[a.AsRationalId].Equals(_rationalTable[b.AsRationalId]);
            // Compounds and PSTR descend: use an explicit work-stack (O(1) C#
            // stack, no per-element recursion) with a visited-pair set so a
            // cyclic / rational term (X=f(X), Y=f(Y), X==Y) terminates
            // co-inductively instead of overflowing the C# stack — an
            // uncatchable crash.
            case Tag.Str:
            case Tag.Lis:
            case Tag.Pstr:
                return StructuralCompareIterative(a, b);
            default:
                throw new NotSupportedException(
                    $"AreStructurallyEqual: tag {a.Tag} is not yet supported.");
        }
    }

    /// <summary>Beyond this many descent steps in a single comparison the walk
    /// assumes it may be inside a cycle and switches on the visited-pair set
    /// (see <see cref="StructuralCompareIterative"/>). Chosen well above any
    /// realistic acyclic term so the common case never allocates / probes the
    /// set — a comparison of two 65 000-node terms stays on the fast path — yet
    /// low enough that a cyclic term terminates in well under a millisecond.</summary>
    private const int StructEqCycleThreshold = 1 << 16;

    /// <summary>Iterative structural comparison of two compound / PSTR cells.
    /// Replaces the former mutually-recursive <c>AreStrStructurallyEqual</c> /
    /// <c>AreLisStructurallyEqual</c> descent, which used one C# frame per node
    /// and so overflowed the (guard-less) C# stack on a cyclic term — an
    /// uncatchable process crash. The explicit work-stack keeps
    /// C# stack use O(1) regardless of term depth.
    ///
    /// <para>Cycle handling is <em>lazy</em>: for the first
    /// <see cref="StructEqCycleThreshold"/> descent steps the walk runs without
    /// any bookkeeping — this is the hot path, and a proper acyclic term
    /// finishes here at the same cost as the old spine-loop code (leaves are
    /// compared inline; a list-of-primitives never touches the work-stack).
    /// Only if the step budget is exceeded — which an acyclic term of realistic
    /// size never does, but a cyclic/rational term does immediately — does it
    /// engage a visited set of <c>(aAddr,bAddr)</c> structure-pairs. From then
    /// on, re-encountering a pair already in progress means "equal so far", the
    /// greatest-fixpoint (co-inductive) reading of <c>==</c> that SWI-Prolog
    /// also gives, and the walk terminates. Both scratch collections are pooled
    /// on the engine and cleared on entry; the walk never re-enters
    /// <see cref="AreStructurallyEqual"/>, so no re-entrancy guard is
    /// needed.</para></summary>
    private bool StructuralCompareIterative(Cell topA, Cell topB)
    {
        List<Cell> stack = _structEqStack ??= new List<Cell>(64);
        stack.Clear();
        HashSet<long>? visited = null;   // engaged lazily past the step budget
        int steps = 0;
        // Each pending pair is two consecutive entries (a then b).
        stack.Add(topA); stack.Add(topB);
        while (stack.Count > 0)
        {
            Cell b = stack[stack.Count - 1];
            Cell a = stack[stack.Count - 2];
            stack.RemoveRange(stack.Count - 2, 2);
            a = ResolveForStructuralCompare(a);
            b = ResolveForStructuralCompare(b);
            if (a == b) continue;   // the same cell: a shared subterm is not walked

            if (TryCompareLeafPair(a, b, out bool leafEqual))
            {
                if (!leafEqual) return false;
                continue;
            }
            // a and b are same-tag compounds/PSTR (TryCompareLeafPair returns
            // false only when both share a descending tag). Count the descent
            // and, once over budget, start tracking visited structure-pairs.
            if (++steps == StructEqCycleThreshold)
                (visited = _structEqVisited ??= new HashSet<long>()).Clear();

            // Both PSTR of the same presentation: bulk-compare the packed runs
            // and hand on the tails. Strictly an optimisation over the
            // element-wise spine below, which handles every other pairing —
            // including a kind mismatch, where the heads differ by tag.
            if (a.Tag == Tag.Pstr && b.Tag == Tag.Pstr && a.AsPstrKind == b.AsPstrKind)
            {
                if (!ArePstrCodesEqual(a, b)) return false;
                stack.Add(PstrFinalTailCell(a));
                stack.Add(PstrFinalTailCell(b));
                continue;
            }
            switch (a.Tag)
            {
                case Tag.Str:
                {
                    int aIdx = a.AsHeapIndex, bIdx = b.AsHeapIndex;
                    if (visited != null && !visited.Add(PairKey(aIdx, bIdx)))
                        break;   // cycle: equal so far
                    int aFid = _heap[aIdx].AsFunctorId, bFid = _heap[bIdx].AsFunctorId;
                    if (aFid != bFid) return false;
                    var (_, arity) = FunctorTable.Lookup(aFid);
                    for (int i = 1; i <= arity; i++)
                    {
                        stack.Add(_heap[aIdx + i]);
                        stack.Add(_heap[bIdx + i]);
                    }
                    break;
                }
                case Tag.Lis:
                case Tag.Pstr:
                {
                    // Walk the spine inline: compare each head-pair in place
                    // (only a compound head is pushed for descent), so a proper
                    // list of primitives runs at spine-loop speed with no
                    // work-stack traffic. Either side may be packed — the uncons
                    // hides which. Past the budget, every visited position pair
                    // is recorded so a cyclic spine (X=[1|X]) terminates.
                    Cell ca = a, cb = b;
                    while (true)
                    {
                        if (visited != null
                            && !visited.Add(PairKey(SpineKey(ca), SpineKey(cb))))
                            break;   // cyclic spine — equal so far
                        TryUnconsListLike(ca, out Cell hac, out Cell tac);
                        TryUnconsListLike(cb, out Cell hbc, out Cell tbc);
                        Cell ha = ResolveForStructuralCompare(hac);
                        Cell hb = ResolveForStructuralCompare(hbc);
                        if (TryCompareLeafPair(ha, hb, out bool headEqual))
                        {
                            if (!headEqual) return false;
                        }
                        else { stack.Add(ha); stack.Add(hb); }   // compound head

                        Cell ta = ResolveForStructuralCompare(tac);
                        Cell tb = ResolveForStructuralCompare(tbc);
                        if (ta == tb) break;
                        if (IsListLike(ta) && IsListLike(tb))
                        {
                            if (++steps == StructEqCycleThreshold)
                                (visited = _structEqVisited ??= new HashSet<long>()).Clear();
                            ca = ta; cb = tb;
                            continue;
                        }
                        stack.Add(ta); stack.Add(tb);   // final tail pair
                        break;
                    }
                    break;
                }
                default:
                    throw new NotSupportedException(
                        $"AreStructurallyEqual: tag {a.Tag} is not yet supported.");
            }
        }
        return true;
    }

    /// <summary>Compares two already-resolved cells when at least one side is a
    /// leaf. Returns <c>true</c> and sets <paramref name="equal"/> when the pair
    /// is fully decided here (mismatched tags, or both leaves); returns
    /// <c>false</c> when both are the same descending tag (Str / Lis / Pstr) and
    /// the caller must recurse into their contents.</summary>
    private bool TryCompareLeafPair(Cell a, Cell b, out bool equal)
    {
        // Both list-like (cons and/or PSTR): not decided here, descend.
        if (IsListLike(a) && IsListLike(b)) { equal = false; return false; }
        if (a.Tag != b.Tag) { equal = false; return true; }
        switch (a.Tag)
        {
            case Tag.Ref: equal = a.AsHeapIndex == b.AsHeapIndex; return true;
            case Tag.Atom: equal = a.AsAtomId == b.AsAtomId; return true;
            case Tag.Int: equal = a.AsInt == b.AsInt; return true;
            case Tag.Float:
                equal = Cell.DecodeFloat(a, _heap[a.FloatPairedIndex])
                     == Cell.DecodeFloat(b, _heap[b.FloatPairedIndex]);
                return true;
            case Tag.Functor: equal = a.AsFunctorId == b.AsFunctorId; return true;
            case Tag.Foreign:
                equal = ReferenceEquals(_foreignTable[a.AsForeignId],
                                        _foreignTable[b.AsForeignId]);
                return true;
            case Tag.BigInt:
                equal = BigIntEquals(a, b);
                return true;
            case Tag.Rational:
                equal = _rationalTable[a.AsRationalId].Equals(_rationalTable[b.AsRationalId]);
                return true;
            default:
                // Str / Lis / Pstr — a descending tag; not decided here.
                equal = false;
                return false;
        }
    }

    /// <summary>A pair of heap positions as the key of a set of pairs. Mixed: the
    /// hash of a <c>long</c> is its two halves XORed, which is one value for every
    /// pair a constant distance apart.</summary>
    public static long PairKey(int a, int b)
        => unchecked((((long)a << 32) | (uint)b) * (long)0x9E3779B97F4A7C15);

    /// <summary>Position key for the cycle-detection set. A cons cell is
    /// identified by its pair index; a PSTR slice by where in its buffer it
    /// starts, which advances monotonically, so a packed run cannot spin.</summary>
    private static int SpineKey(Cell c)
        => c.Tag == Tag.Lis
            ? c.AsHeapIndex
            : ~(c.AsPstrBufferIndex * Cell.PstrCodeUnitsPerBuffer + c.AsPstrOffset);

    private Cell ResolveForStructuralCompare(Cell c)
    {
        // An attributed variable is still a variable: it
        // normalizes to a REF at its home address — its payload already
        // *is* that address — so == compares it by identity, like any
        // unbound variable. This also handles a bare ATTVAR cell read
        // straight out of a structure-argument slot.
        if (c.Tag == Tag.AttVar) return Cell.Ref(c.AsHeapIndex);
        if (c.Tag == Tag.Pstr) return NormalizeEmptyPstr(c);
        if (c.Tag != Tag.Ref) return c;
        int addr = Deref(c.AsHeapIndex);
        Cell target = _heap[addr];
        if (target.Tag == Tag.Pstr) return NormalizeEmptyPstr(target);
        return target.Tag is Tag.Ref or Tag.AttVar ? Cell.Ref(addr) : target;
    }

    /// <summary>A zero-length PSTR carries no elements, so it is its own tail —
    /// which is how <c>UnifyPstr</c> already treats it. Collapsing it here means
    /// every comparison, type test and ordering downstream sees the empty list
    /// as the atom <c>[]</c> (or as the variable it is open on), instead of as a
    /// third thing that happens to be tagged PSTR.</summary>
    private Cell NormalizeEmptyPstr(Cell c)
    {
        while (c.Tag == Tag.Pstr && c.AsPstrLength == 0)
        {
            int tailAddr = Deref(ComputePstrTailIndex(c));
            Cell tail = _heap[tailAddr];
            if (tail.Tag is Tag.Ref or Tag.AttVar) return Cell.Ref(tailAddr);
            c = tail;
        }
        return c;
    }

    /// <summary>Peels one element off a list-like cell — a cons cell or a
    /// non-empty PSTR. A PSTR is the list it represents, so both shapes have to
    /// answer the same question, and every walker that compares or orders lists
    /// goes through here rather than reading <c>_heap[idx]</c> / <c>[idx+1]</c>
    /// directly.</summary>
    public bool TryUnconsListLike(Cell c, out Cell head, out Cell tail)
    {
        if (c.Tag == Tag.Lis)
        {
            int idx = c.AsHeapIndex;
            // An ATTVAR cell names its own slot — the payload is its key in the
            // attribute table — so it leaves here as a REF to that slot. A
            // caller storing the peeled cell somewhere else (append/3 rebuilding
            // a spine, say) would otherwise plant a second cell claiming a home
            // that is not its own address, and the next lookup through it dies
            // on a missing record. A plain unbound REF is a self-pointer and
            // copies harmlessly; only the attributed one has to be re-pointed.
            head = _heap[idx];
            if (head.Tag == Tag.AttVar) head = Cell.Ref(idx);
            tail = _heap[idx + 1];
            if (tail.Tag == Tag.AttVar) tail = Cell.Ref(idx + 1);
            return true;
        }
        if (c.Tag == Tag.Pstr && c.AsPstrLength > 0)
        {
            int cp = PstrHeadCodePoint(c, out int span);
            head = PstrHeadCell(c.AsPstrKind, cp);
            if (c.AsPstrLength == span)
            {
                tail = _heap[Deref(ComputePstrTailIndex(c))];
                if (tail.Tag is Tag.Ref or Tag.AttVar)
                    tail = Cell.Ref(Deref(ComputePstrTailIndex(c)));
            }
            else
            {
                int absoluteStart = c.AsPstrOffset + span;
                tail = Cell.Pstr(
                    c.AsPstrLength - span,
                    c.AsPstrBufferIndex + absoluteStart / Cell.PstrCodeUnitsPerBuffer,
                    absoluteStart % Cell.PstrCodeUnitsPerBuffer,
                    c.AsPstrKind, c.AsPstrIsAstral);
            }
            return true;
        }
        head = default;
        tail = default;
        return false;
    }

    /// <summary>True when the cell denotes a non-empty list — a cons cell or a
    /// non-empty PSTR. The two are the same thing to every list operation.</summary>
    public static bool IsListLike(Cell c)
        => c.Tag == Tag.Lis || (c.Tag == Tag.Pstr && c.AsPstrLength > 0);

    /// <summary>Public form of <see cref="NormalizeEmptyPstr"/> for builtins
    /// that classify or order a cell: an empty PSTR is its tail.</summary>
    public Cell NormalizeListCell(Cell c) => c.Tag == Tag.Pstr ? NormalizeEmptyPstr(c) : c;

    /// <summary>Compares the leading code units of two PSTRs (<see cref="Tag.Pstr"/>)
    /// — the packed (possibly partial) char-code sequence, not the tail. A PSTR is
    /// a code sequence with a tail; <see cref="AppendPstrChain"/> walks the full Pstr
    /// chain (incl. lazy-concat continuation segments) and stops at the first
    /// non-Pstr tail. Two PSTRs are equal iff their materialized leading code units
    /// are equal and their final tails are structurally equal; the caller
    /// (<see cref="StructuralCompareIterative"/>) compares the tails as an ordinary
    /// pending pair, so this returns only the code-sequence verdict. Cell-based —
    /// <see cref="AppendPstrChain"/> reads the cell, not a header index.</summary>
    private bool ArePstrCodesEqual(Cell a, Cell b)
    {
        var sbA = new System.Text.StringBuilder(a.AsPstrLength);
        var sbB = new System.Text.StringBuilder(b.AsPstrLength);
        AppendPstrChain(sbA, a);
        AppendPstrChain(sbB, b);
        if (sbA.Length != sbB.Length) return false;
        for (int i = 0; i < sbA.Length; i++)
            if (sbA[i] != sbB[i]) return false;
        return true;
    }

    /// <summary>The first tail cell of a PSTR chain that is not a same-kind
    /// PSTR (mirrors the tail-following loop in <see cref="AppendPstrChain"/>).
    /// A packed list may be partial, so this is where a caller finds out
    /// whether it ends in <c>[]</c> or in an unbound variable.</summary>
    public Cell PstrFinalTailCell(Cell header)
    {
        TextKind kind = header.AsPstrKind;
        while (header.Tag == Tag.Pstr && header.AsPstrKind == kind)
        {
            int tailIdx = ComputePstrTailIndex(header);
            Cell tail = _heap[tailIdx];
            if (tail.Tag == Tag.Ref)
                tail = _heap[Deref(tail.AsHeapIndex)];
            header = tail;
        }
        return header;
    }

    /// <summary>Sets <c>CP</c> directly. The interpreter uses this from the <c>call</c>
    /// instruction; tests use it to seed the engine state before running a fragment.
    /// public so persisted-IL assemblies (loaded into the
    /// process without InternalsVisibleTo) can call it from emitted IL.</summary>
    public void SetCp(int cp) => _cp = cp;

    // SHUMWAY_TRAP_PC=<hex> forensics: print the C# stack the moment P is set
    // to the trapped address. -1 (and JIT-eliminated checks) by default.
    public static readonly int TrapPc =
        System.Environment.GetEnvironmentVariable("SHUMWAY_TRAP_PC") is { } s
            ? System.Convert.ToInt32(s, 16) : -1;
    private void TrapPcHit(int pc)
        => System.Console.Error.WriteLine(
            $"[TRAP-PC] P set to 0x{pc:X} (from P=0x{_p:X}, gen={ProgramGeneration},"
            + $" srcByte={(CurrentProgram is { } cp && _p >= 0 && _p < cp.Length ? cp[_p] : -1):X2})"
            + $"\n{System.Environment.StackTrace}");

    /// <summary>Sets <c>PC</c> directly. Used by the interpreter for jumps
    /// (<c>execute</c>, <c>proceed</c>) and by Run for the initial entry point.
    /// public so persisted-IL assemblies (loaded into the
    /// process without InternalsVisibleTo) can call it from emitted IL.</summary>
    [System.Runtime.CompilerServices.MethodImpl(HelperImpl.Fixed)]
    public void SetPc(int pc)
    {
        if (TrapPc >= 0 && pc == TrapPc) TrapPcHit(pc);
        _p = pc;
    }

    /// <summary>Advances <c>PC</c> by <paramref name="delta"/> bytes. Used by the
    /// interpreter to step past straight-line instructions.</summary>
    internal void AdvancePc(int delta)
    {
        _p += delta;
        if (TrapPc >= 0 && _p == TrapPc) TrapPcHit(_p);
    }

    /// <summary>the address a backtrackable builtin's CP
    /// resume should jump to after a successful retry. Set by the caller
    /// just before invoking <c>entry.Impl</c>:
    /// <list type="bullet">
    /// <item>Tier-0 sets it to the post-<c>call_builtin</c> address
    ///   (<c>pc + 9</c>) — the next bytecode instruction.</item>
    /// <item>Tier-1 IL sets it to a resume marker that the dispatcher
    ///   decodes back to the IL caller.</item>
    /// </list>
    /// Builtins that call <see cref="ResumeAtReturnPc"/> from inside a
    /// CP-resume delegate must capture this value at push time — don't
    /// derive it from <c>engine.P</c>: that only holds under Tier-0, where
    /// Pc happens to be the <c>call_builtin</c> opcode address; under
    /// Tier-1 Pc is stale and the resume lands mid-instruction.
    /// Public so persisted IL (loaded without InternalsVisibleTo) can
    /// set it from emitted code.</summary>
    public int BuiltinReturnPc { get; set; }

    /// <summary>Sets <c>B0</c> directly. The interpreter writes <c>_b</c> into this
    /// before any <c>call</c> or <c>execute</c> so the callee's <c>neck_cut</c> sees
    /// the right barrier. public so persisted-IL assemblies
    /// (loaded into the process without InternalsVisibleTo) can call it from
    /// emitted IL.</summary>
    public void SetB0(int b0) => _b0 = b0;

    /// <summary>ADR-035 D5+ — the debugger moved the next-statement pointer during a stop.
    /// The interpreter's dispatch loop holds the stopped instruction in locals (pc,
    /// opByte): without this flag it would execute that instruction anyway when the stop
    /// returns, clobbering the move. Every port-hook site checks it right after the hook
    /// and, when set, abandons the pending instruction and re-enters the loop at the
    /// redirected <c>P</c>. Set via <see cref="RedirectPc"/>, consumed via
    /// <see cref="TakeDebugPcRedirect"/>.</summary>
    public bool DebugPcRedirected { get; private set; }

    public void RedirectPc(int pc)
    {
        _p = pc;
        DebugPcRedirected = true;
    }

    public bool TakeDebugPcRedirect()
    {
        if (!DebugPcRedirected) return false;
        DebugPcRedirected = false;
        return true;
    }

    /// <summary>ADR-035 D5+ — restore <c>E</c> to an ancestor frame (the debugger's
    /// back-to-head rewind pops the current frame by returning to its caller's recorded
    /// goal). The frames above become dead stack, reclaimed by the next allocate.</summary>
    public void SetE(int e) => _e = e;

    /// <summary>ADR-035 D5+ — is <paramref name="b"/> still on the live choice-point
    /// chain (or the no-choice-point sentinel below it)? A rewind may only restore
    /// <c>B</c> to a choice point that still exists: one discarded by a cut since the
    /// mark was recorded is gone, and the rewind that would resurrect it is refused.</summary>
    public bool IsChoicePointInChain(int b)
    {
        int cursor = _b;
        while (cursor >= 0)
        {
            if (cursor == b) return true;
            int arity = (int)_stack[cursor + CpArityOffset].Data;
            int prev = (int)_stack[cursor + CpBOffset(arity)].Data;
            if (prev == cursor) return false;   // self-pointing corruption guard
            cursor = prev;
        }
        return b == cursor;   // the no-choice-points sentinel (-1) matches itself
    }

    /// <summary>Sets the write/read mode flag directly. The interpreter writes this
    /// from get_structure/put_structure/get_list/put_list. Exposed for tests that
    /// exercise <c>unify_*</c> opcodes without first running an open instruction.</summary>
    internal void SetWriteMode(bool writeMode) => _writeMode = writeMode;

    /// <summary>Sets the unify pointer directly. Same usage pattern as
    /// <see cref="SetWriteMode"/>.</summary>
    internal void SetUnifyPointer(int idx) => _unifyPointer = idx;

    internal ReadOnlySpan<int> BindingTrailSpan => _bindingTrail.AsSpan(0, _bindingTrailTop);
}

/// <summary>shared mutable holder for the host's dynamic-database
/// generation (the ADR-015 logical-update-view clock). The embedding layer
/// keeps one box per <c>PrologEngine</c>, increments <c>Value</c> wherever it
/// bumps the generation, and hands the same box to every <see cref="Activation"/>
/// it sets up — so the <c>enter_dynamic</c> opcode samples the generation with
/// a plain field read instead of invoking a <c>Func&lt;long&gt;</c> per
/// dynamic-predicate call. Single-writer (the host), read by the engine the
/// host is driving; engine access is serialized by the embedding contract.</summary>
public sealed class GenerationBox
{
    /// <summary>The current generation value.</summary>
    public long Value;
}
