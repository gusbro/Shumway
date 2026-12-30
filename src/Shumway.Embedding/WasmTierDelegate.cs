using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>The wasm tier's <c>PredicateDelegate</c>: a chain driver over the
/// store's group module. One chain stages the engine areas once (pin or
/// copy, fill the mailbox) and runs; in-group calls never leave the module
/// (group compilation turned them into internal jumps), so what remains here
/// is the entry itself, builtins, deopt, and hops to OUT-of-group callees.
///
/// The interpreter contract is unchanged at the edges: Success leaves Cp for
/// the caller; a tail call to a non-wasm callee or a deopt sets Pc +
/// <see cref="Activation.IlTailCallPending"/> and returns true; Fail returns
/// false and backtracking re-enters wasm choice points through their marker
/// BPs. Marker payloads are (functor, address) -- stable across group
/// rebuilds -- and the world translates them to the current build's cursors.</summary>
public sealed class WasmTierDelegate
{
    private readonly int _functorId;
    private readonly IWasmExecutionWorld _world;

    public WasmTierDelegate(int functorId, IWasmExecutionWorld world)
    {
        _functorId = functorId;
        _world = world;
    }

    /// <summary>Diagnostic tallies (all delegates, process-wide): chain
    /// entries, in-chain module switches, deopts, builtin requests, and exits
    /// to the interpreter for tail calls it must dispatch.
    ///
    /// <para>Every site that writes one is <see cref="System.Diagnostics
    /// .ConditionalAttribute"/> on SHUMWAY_DIAG, so a stock build -- Release
    /// or Debug -- has none of it: a diagnostic does not ship in the binary
    /// the user runs, whatever it costs. (It costs little: measured at
    /// 0.05-0.10% of the heaviest run there is, queens 8 under clpfd. That
    /// was never the point.) Build with <c>-p:ShumwayDiag=true</c> to get
    /// them, the same switch the rest of the developer diagnostics use.</para>
    ///
    /// <para>The fields stay so the readers compile; <see
    /// cref="DiagCompiledIn"/> is how a reader knows whether a zero means
    /// "nothing happened" or "nobody counted". Reporting zeros as if they
    /// were measurements is the one failure this must not have.</para></summary>
    public static long DiagEntries, DiagSwitches, DiagDeopts, DiagBuiltins, DiagTailExits;

    /// <summary>Whether this build counts. False in a stock build, and then
    /// every tally below stays at zero because nothing wrote it.</summary>
    public static readonly bool DiagCompiledIn =
#if SHUMWAY_DIAG
        true;
#else
        false;
#endif

    /// <summary>Chain exits taken because the target was in another module
    /// (foreign) versus because the host owed work first (boundary). Only the
    /// first kind is what splitting the group into many modules has to make
    /// cheap; the second survives any arrangement. Kept apart because a single
    /// "switches" number cannot tell a design question from a fact of
    /// life.</summary>
    public static long DiagForeignExits, DiagBoundaryExits;
    /// <summary>Crossings that stayed inside wasm (one module tail-calling
    /// another). The counter a host switch turns into when the hop works.</summary>
    public static long DiagInWasmHops;

    /// <summary>Dispatches through a function's loop and transfers between
    /// functions, from modules compiled with
    /// WasmPredicateCompiler.CountTransfers on.</summary>
    public static long DiagDispatches, DiagTransfers;
    /// <summary>ADR-049 interrupts a module asked for at a boundary (armed
    /// or not: a hookless queue just clears), and wake driver returns
    /// restored inside a chain.</summary>
    public static long DiagWakeInterrupts, DiagWakeReturns;
    /// <summary>Requests per builtin id — which builtins actually cost a
    /// chain exit, to decide what earns open-coding. Diagnostic only.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<int, long>
        DiagBuiltinTally = new();
    /// <summary>Exits per builtin that ended in failure. The share that
    /// fails decides the design before it is written: a builtin that mostly
    /// fails can have its failing path open-coded without the module ever
    /// needing what the succeeding path reads. get_attr/3 was the case that
    /// earned this -- 9% failing, so the cheap path bought nothing and the
    /// image was the only way.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<int, long>
        DiagBuiltinFailTally = new();
    /// <summary>Deopt PCs with a hit count each, for attribution: knowing
    /// where a storm falls is only half of it, the ranking is what says
    /// which instruction to open-code next.
    ///
    /// <para>Sized for a flat distribution, which is the case that matters:
    /// if the deopts spread over hundreds of sites there is no single
    /// instruction to fix, and a table that overflowed would report that as
    /// a handful of sites plus an anonymous remainder -- the shape of the
    /// answer would be lost exactly when it is the answer. So the table is
    /// wide, and open-addressed rather than scanned, because a linear walk
    /// over this many slots on every deopt is no longer free.</para>
    ///
    /// <para>-1 = unused slot; PCs past a full table land in
    /// <see cref="DiagDeoptOverflow"/>.</summary>
    /// <summary>Slots in each site table. A field cannot be
    /// <c>[Conditional]</c>, so the arrays below exist in every build and the
    /// only way to stop a stock one paying for them is to size them to
    /// nothing. Wide enough to hold a flat distribution when the diagnostics
    /// are compiled in, empty when they are not: the methods that index them
    /// are all Conditional, so nothing reads an empty table.</summary>
#if SHUMWAY_DIAG
    public const int DeoptSiteSlots = 1024;
#else
    public const int DeoptSiteSlots = 0;
#endif
    public static readonly long[] DiagDeoptPcs = FreshPcTable();
    public static readonly long[] DiagDeoptHits = new long[DeoptSiteSlots];

    // -1, not 0: pc 0 is a legal address, and a table left at its default
    // would make every slot look occupied by it -- no site is ever claimed
    // and every deopt lands in the overflow. ResetDiag is not enough; a
    // browser session never calls it.
    private static long[] FreshPcTable()
    {
        var a = new long[DeoptSiteSlots];
        for (int i = 0; i < a.Length; i++) a[i] = -1;
        return a;
    }
    /// <summary>Deopts whose PC did not fit the table.</summary>
    public static long DiagDeoptOverflow;
    /// <summary>Host switches by (functor, address): the crossings the in-wasm
    /// hop did not take, which is what tells where a hop is missing. Same
    /// bounded shape as the deopt sites. Diagnostic.</summary>
    public static readonly long[] DiagSwitchKeys = FreshPcTable();
    public static readonly long[] DiagSwitchHits = new long[DeoptSiteSlots];
    /// <summary>Key slots at the first deopt: DiagA (which guard sent it
    /// aside, when the site writes one), flags, TR, trail limit, H,
    /// watermark, ST, stack limit. Null until one fires.</summary>
    public static long[]? DiagFirstDeoptSlots;

    /// <summary>Ticks spent inside the tier delegate, counted only at the
    /// outermost entry so a nested chain (a findall re-entering the engine
    /// from a builtin) is not added twice.
    ///
    /// <para>What this is for: the world's own inWasm and stage counters
    /// accounted for about a third of a browser run's wall time, and the
    /// other two thirds had no name. Naming them is the difference between
    /// optimising a fifth of the clock and guessing. Everything below sums:
    /// delegate = inWasm + stage + builtins + the C# glue of the verdict
    /// loop, and wall - delegate is the interpreter, the query setup and the
    /// answer.</para></summary>
    public static long DiagDelegateTicks;
    /// <summary>Ticks inside builtin implementations, at every depth. A
    /// builtin that re-enters the engine carries the nested chain's time with
    /// it, which is why the glue is computed as a remainder rather than
    /// measured on its own.</summary>
    public static long DiagBuiltinTicks;
#if SHUMWAY_DIAG
    // Only the depth counter is conditional: the two tick fields are public
    // surface the report reads, and a field cannot be [Conditional].
    private static int _delegateDepth;
#endif

    /// <summary>How often each meta-call guard sent a call aside, indexed by
    /// the code the emitter stamps into DiagA.
    ///
    /// <para>The last deopt's guard names one sample, and a run with several
    /// declining sites needs the distribution: "which guard, how often" is
    /// the question, and answering it with a single sample is how a site that
    /// declines 400 times hides behind one that declines once.</para>
    ///
    /// <para>Only meaningful with WasmPredicateCompiler.DebugMetaGuards on,
    /// which is what puts the stamps in the emitted code; without it every
    /// deopt reads guard 0.</para></summary>
    // 32, not 16: the codes run past 16 and an index at or over the length
    // was dropped silently, so the cut's own decline never appeared.
    public static readonly long[] DiagMetaGuardHist = new long[64];

    /// <summary>The goal functor last seen at each reason code, where the
    /// site stamped one (DiagB). A histogram row says 400 meta-calls found
    /// no marker; only this says 400 of what -- and a reason whose functor
    /// cannot be named in the current tables is itself a finding.</summary>
    public static readonly long[] DiagGuardFids = new long[64];

    /// <summary>Every key a meta cache probe missed with (guard 9), and how
    /// often: <see cref="DiagGuardFids"/> keeps the last one, which names a
    /// goal but not the one that dominates. The key is
    /// WasmResumeTable.MetaKey's.</summary>
    public static readonly Dictionary<long, long> DiagMetaMissKeys = new();

    /// <summary>Why a builtin was requested, where the form that declined
    /// it stamped a reason (DiagA): (builtin id &lt;&lt; 8 | reason) -> hits.
    /// A request with no stamp is the builtin having no form at all.
    /// </summary>
    public static readonly Dictionary<long, long> DiagRequestReasons = new();

    /// <summary>DiagA and DiagB as of the last deopt, not the first.
    /// <see cref="DiagFirstDeoptSlots"/> samples the first, which on a run
    /// with twelve deopt sites need not be the interesting one -- a guard
    /// reading zero there says nothing. The last is the one that was still
    /// happening when the run gave up.</summary>
    public static long DiagLastGuard, DiagLastGuardFid;

    /// <summary>Diagnostic tripwire: scan the heap for an AttVar cell with
    /// no attr-table record after every delegate return. Off by default.</summary>
    public static bool DiagOrphanScan;

    /// <summary>Clears every tally. jit_compile(status) calls this after
    /// reporting, so each status reads as the delta since the previous one
    /// and a goal can be measured on its own -- totals since boot answer a
    /// question nobody asked and read as if they belonged to the last
    /// query.</summary>
    public static void ResetDiag()
    {
        DiagEntries = DiagSwitches = DiagDeopts = DiagBuiltins = DiagTailExits = 0;
        DiagForeignExits = DiagBoundaryExits = DiagInWasmHops = 0;
        DiagDispatches = DiagTransfers = 0;
        DiagWakeInterrupts = DiagWakeReturns = 0;
        DiagMaxStackTop = DiagMaxChoiceTop = 0;
        DiagCpCensus = DiagEnvCensus = null;
        for (int i = 0; i < DiagBuiltinCallerKeys.Length; i++)
        { DiagBuiltinCallerKeys[i] = -1; DiagBuiltinCallerHits[i] = 0; }
        DiagBuiltinTally.Clear();
        DiagBuiltinFailTally.Clear();
        for (int i = 0; i < DiagDeoptPcs.Length; i++) { DiagDeoptPcs[i] = -1; DiagDeoptHits[i] = 0; }
        DiagDeoptOverflow = 0;
        for (int i = 0; i < DiagSwitchKeys.Length; i++) { DiagSwitchKeys[i] = -1; DiagSwitchHits[i] = 0; }
        for (int i = 0; i < DiagForeignKeys.Length; i++)
        { DiagForeignKeys[i] = -1; DiagForeignHits[i] = 0; }
        DiagFirstDeoptSlots = null;
        DiagFirstRestoreGuard = null;
        DiagDelegateTicks = DiagBuiltinTicks = 0;
        System.Array.Clear(DiagMetaGuardHist, 0, DiagMetaGuardHist.Length);
        System.Array.Clear(DiagGuardFids, 0, DiagGuardFids.Length);
        DiagMetaMissKeys.Clear();
        DiagRequestReasons.Clear();
    }


    /// <summary>The two values the restore path's extra-trail guard compares
    /// at the first deopt: the top saved in the choice point (ctl[5]) and the
    /// live one. They are supposed to be equal whenever nothing attributed
    /// was bound; a run whose every Trust steps aside says they are not, and
    /// the pair below says which side is wrong. Captured once, so nothing
    /// here is on a hot path.</summary>
    public static long[]? DiagFirstRestoreGuard;
    /// <summary>Capture the guard only at this pc (0 = never). Diagnostic.</summary>
    public static int DiagGuardPc;

    private static void CaptureRestoreGuard(Activation engine, IWasmChainContext cx)
    {
        int b = engine.B;
        var stack = engine.WasmStackView;
        if (b < 0 || b >= stack.Length) return;
        // [arity | A1..Aarity | CE CP B BP bindingTop extraTop heapTop ...]
        int arity = (int)stack[b].Data;
        int ctl = b + 1 + arity;
        if ((uint)(ctl + 5) >= (uint)stack.Length) return;
        DiagFirstRestoreGuard ??= new long[8];
        var cap = new[]
        {
            b, arity,
            stack[ctl + 5].Data,                    // the raw saved cell
            (long)(int)stack[ctl + 5].Data,         // ...as the emitter reads it
            engine.ExtraTrailTop,                   // the live top, managed
            cx.ReadSlot(WasmAbi.ExtraTrailTop),     // ...as the mailbox has it
            cx.ReadSlot(WasmAbi.DiagA),             // what the guard saw: saved
            cx.ReadSlot(WasmAbi.DiagB),             // what the guard saw: live
        };
        System.Array.Copy(cap, DiagFirstRestoreGuard, 8);
    }

    // Every counter below is written only through these, so one attribute
    // per hook strips the lot. A [Conditional] call takes its arguments with
    // it, so a caller pays nothing to compute them either.
    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountEntry() => DiagEntries++;

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountTailExit() => DiagTailExits++;

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountWakeInterrupt() => DiagWakeInterrupts++;

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountWakeReturn() => DiagWakeReturns++;

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountDeopt(long pc) { DiagDeopts++; NoteDeoptPc(pc); }

    /// <summary>The id of =/2, which a <see cref="WasmAbi.UnifyCellsRequest"/>
    /// is counted as. Resolved at the first request: the registry fills
    /// after this class's statics.</summary>
    private static int UnifyBuiltinId
    {
        get
        {
            if (_unifyBuiltinId < 0 && Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(
                    FunctorTable.Intern(AtomTable.Intern("=", permanent: true).Id, 2), out int eq))
                _unifyBuiltinId = eq;
            return _unifyBuiltinId;
        }
    }

    private static int _unifyBuiltinId = -1;

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountBuiltin(int builtinId)
    {
        DiagBuiltins++;
        DiagBuiltinTally.AddOrUpdate(builtinId, 1, (_, n) => n + 1);
    }

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountRequestReason(IWasmChainContext cx, int builtinId)
    {
        long reason = cx.ReadSlot(WasmAbi.DiagA);
        if (reason == 0) return;
        long key = ((long)builtinId << 8) | (reason & 0xFF);
        DiagRequestReasons[key] = DiagRequestReasons.GetValueOrDefault(key) + 1;
        // Read once: the next request may come from a form with no stamps.
        cx.WriteSlot(WasmAbi.DiagA, 0);
    }

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountBuiltinFail(int builtinId)
        => DiagBuiltinFailTally.AddOrUpdate(builtinId, 1, (_, n) => n + 1);

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountHops(long hops) => DiagInWasmHops += hops;

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountTransfers(long dispatches, long transfers)
    {
        DiagDispatches += dispatches;
        DiagTransfers += transfers;
    }

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CaptureLastGuard(IWasmChainContext cx)
    {
        DiagLastGuard = cx.ReadSlot(WasmAbi.DiagA);
        DiagLastGuardFid = cx.ReadSlot(WasmAbi.DiagB);
        if ((ulong)DiagLastGuard < (ulong)DiagMetaGuardHist.Length)
        {
            DiagMetaGuardHist[DiagLastGuard]++;
            DiagGuardFids[DiagLastGuard] = DiagLastGuardFid;
            if (DiagLastGuard == 9)
                DiagMetaMissKeys[DiagLastGuardFid] = DiagMetaMissKeys.GetValueOrDefault(DiagLastGuardFid) + 1;
        }
        // Cleared, because this runs on every deopt and only a meta-call
        // decline writes the slot. Left standing, the code from one decline
        // would be read again by the next deopt from anywhere, and the
        // histogram would report a cause that instruction never had.
        cx.WriteSlot(WasmAbi.DiagA, 0);
    }

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CaptureFirstDeoptSlots(IWasmChainContext cx)
    {
        if (DiagFirstDeoptSlots is not null) return;
        DiagFirstDeoptSlots = new[]
        {
            cx.ReadSlot(WasmAbi.DiagA),
            cx.ReadSlot(WasmAbi.DiagB),
            cx.ReadSlot(WasmAbi.Flags),
            cx.ReadSlot(WasmAbi.TrailTop),
            cx.ReadSlot(WasmAbi.TrailLimit),
            cx.ReadSlot(WasmAbi.HeapTop),
            cx.ReadSlot(WasmAbi.HeapWatermark),
            cx.ReadSlot(WasmAbi.StackTop),
            cx.ReadSlot(WasmAbi.StackLimit),
        };
    }

    private static long BuiltinClockStart()
    {
#if SHUMWAY_DIAG
        return System.Diagnostics.Stopwatch.GetTimestamp();
#else
        return 0;
#endif
    }

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void BuiltinClockStop(long t0)
        => DiagBuiltinTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;

    /// <summary>The callees a chain could not continue into, by functor.
    /// The count alone says how much there is to remove; it does not say
    /// what to remove, and the two answers point at different work -- a
    /// handful of predicates carrying millions of exits is a promotion
    /// question, millions of distinct ones is an architecture question.
    /// </summary>
    private static readonly long[] DiagForeignKeys = FreshPcTable();
    private static readonly long[] DiagForeignHits = new long[DeoptSiteSlots];

    /// <summary>Builtin requests by (builtin, requesting predicate). The
    /// plain tally says which builtin a run leaves for; when one of them
    /// is the whole run, the next question is always who is asking, and
    /// the answer names a clause to read.</summary>
    private static readonly long[] DiagBuiltinCallerKeys = FreshPcTable();
    private static readonly long[] DiagBuiltinCallerHits = new long[DeoptSiteSlots];

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountBuiltinCaller(int builtinId, int callerFid)
        => NoteSite(DiagBuiltinCallerKeys, DiagBuiltinCallerHits,
                    ((long)builtinId << 32) | (uint)callerFid);

    /// <summary>(builtin id, caller functor, hits), heaviest first.
    /// Diagnostic.</summary>
    public static List<(int BuiltinId, int CallerFid, long Hits)> BuiltinCallerRanking()
    {
        var r = new List<(int, int, long)>();
        for (int i = 0; i < DiagBuiltinCallerKeys.Length; i++)
            if (DiagBuiltinCallerKeys[i] >= 0)
                r.Add(((int)(DiagBuiltinCallerKeys[i] >> 32),
                       (int)DiagBuiltinCallerKeys[i], DiagBuiltinCallerHits[i]));
        r.Sort((x, y) => y.Item3.CompareTo(x.Item3));
        return r;
    }

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountForeignExit(int functorId)
    {
        DiagForeignExits++;
        NoteSite(DiagForeignKeys, DiagForeignHits, functorId);
    }

    /// <summary>The foreign-exit callees, heaviest first: (functor, hits).
    /// Diagnostic.</summary>
    public static List<(int Fid, long Hits)> ForeignRanking()
    {
        var r = new List<(int, long)>();
        for (int i = 0; i < DiagForeignKeys.Length; i++)
            if (DiagForeignKeys[i] >= 0) r.Add(((int)DiagForeignKeys[i], DiagForeignHits[i]));
        r.Sort((x, y) => y.Item2.CompareTo(x.Item2));
        return r;
    }

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountBoundaryExit() => DiagBoundaryExits++;

    /// <summary>How high the WAM stack ever stood while the tier held
    /// control. A tier that fails to reclaim shows up here and nowhere
    /// else: the answers stay right until the buffer runs out.</summary>
    public static long DiagMaxStackTop, DiagMaxChoiceTop;

    /// <summary>Whose choice points those are, taken once, the first time
    /// the stack passes a height no healthy run reaches. A count says the
    /// tier is not reclaiming; only the chain says what it is not
    /// reclaiming -- and whether the points are live at all, since this
    /// walks the B chain and a dead point is not on it.</summary>
    public static string? DiagCpCensus;

    /// <summary>High enough that no correct run reaches it (a healthy
    /// stage of the same corpus peaks around 400) and low enough to catch
    /// the runaway while walking it is still affordable.</summary>
    public static long CpCensusStackAbove = 1_000_000;

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void NoteAreas(IWasmChainContext cx, Activation engine)
    {
        long st = cx.ReadSlot(WasmAbi.StackTop);
        if (st > DiagMaxStackTop) DiagMaxStackTop = st;
        long ct = cx.ReadSlot(WasmAbi.ChoiceTop);
        if (ct > DiagMaxChoiceTop) DiagMaxChoiceTop = ct;
        // The tier half of the same trace. The mailbox scalars are the
        // live ones here; the engine fields are only refreshed on sync.
        Shumway.Core.Diagnostics.AreaTrace.Note(
            engine.CellsAllocated + cx.ReadSlot(WasmAbi.CellsClaimed),
            (int)st, (int)ct, (int)cx.ReadSlot(WasmAbi.HeapTop));
        if (DiagCpCensus is null && st > CpCensusStackAbove)
        {
            DiagCpCensus = CensusChoicePoints(engine);
            DiagEnvCensus = CensusEnvironments(engine);
        }
    }

    /// <summary>The same for the environment chain. A stack held by
    /// frames and a stack held by alternatives are different faults,
    /// and only walking both says which one this is.</summary>
    public static string? DiagEnvCensus;

    /// <summary>What a saved continuation points at. A frame the tier
    /// built holds a resume marker, not a bytecode address: read as an
    /// address it resolves to whichever predicate happens to sit below
    /// the marker base and reports offsets in the billions.</summary>
    private static string Indicator(int fid)
    {
        var (atomId, arity) = FunctorTable.Lookup(fid);
        return $"{AtomTable.GetById(atomId)?.Name}/{arity}";
    }

    private static string DescribeReturn(Activation engine, int cp)
    {
        if (Activation.IsResumeMarker(cp))
        {
            var (fid, addr) = Activation.DecodeResumeMarker(cp);
            string name;
            try
            {
                var (aid, ar) = Shumway.Core.FunctorTable.Lookup(fid);
                name = (Shumway.Core.AtomTable.GetById(aid)?.Name ?? "?") + "/" + ar;
            }
            catch (System.Exception) { name = "fid" + fid; }
            return "marker " + name + "@" + addr;
        }
        // The return address is the instruction after the call, so -1
        // keeps a call in the last byte of its predicate from being
        // attributed to the next one.
        return engine.ResolveAddressToLabel?.Invoke(cp - 1) ?? $"@0x{cp:X}";
    }

    private static string CensusEnvironments(Activation engine)
    {
        var byLabel = new Dictionary<string, int>();
        int walked = 0;
        bool capped = false;
        int lowest = int.MaxValue, highest = int.MinValue;
        var seen = new HashSet<int>();
        bool cycled = false;
        foreach (var (e, ret) in engine.EnumerateEnvironmentFrames())
        {
            if (++walked > 200_000) { capped = true; break; }
            // Positions, not addresses: a frame seen twice means the
            // chain loops, which reads exactly like a deep recursion
            // through the return addresses alone.
            if (!seen.Add(e)) { cycled = true; break; }
            if (e < lowest) lowest = e;
            if (e > highest) highest = e;
            string label = DescribeReturn(engine, ret);
            byLabel.TryGetValue(label, out int n);
            byLabel[label] = n + 1;
        }
        var sb = new System.Text.StringBuilder();
        sb.Append("walked ").Append(walked).Append(capped ? "+ (capped)" : "")
          .Append(" frames, ").Append(seen.Count).Append(" distinct positions, ")
          .Append(byLabel.Count).Append(" distinct callers");
        if (cycled) sb.Append(" -- THE CHAIN LOOPS");
        if (seen.Count > 0)
            sb.Append("; span ").Append(lowest).Append("..").Append(highest);
        var top = new List<KeyValuePair<string, int>>(byLabel);
        top.Sort((x, y) => y.Value.CompareTo(x.Value));
        for (int i = 0; i < top.Count && i < 12; i++)
            sb.Append("; ").Append(top[i].Value).Append(' ').Append(top[i].Key);
        return sb.ToString();
    }

    private static string CensusChoicePoints(Activation engine)
    {
        var byLabel = new Dictionary<string, int>();
        int walked = 0;
        bool capped = false;
        foreach (var (_, bp, _) in engine.EnumerateChoicePoints())
        {
            // A chain this long has already answered the question, and
            // walking every one of tens of millions would itself hang.
            if (++walked > 200_000) { capped = true; break; }
            string label = bp == Activation.IlChoicePointSentinelBp
                ? "[il-sentinel]" : DescribeReturn(engine, bp);
            byLabel.TryGetValue(label, out int n);
            byLabel[label] = n + 1;
        }
        var sb = new System.Text.StringBuilder();
        sb.Append("walked ").Append(walked).Append(capped ? "+ (capped)" : "")
          .Append(" live choice points, ").Append(byLabel.Count).Append(" distinct");
        var top = new List<KeyValuePair<string, int>>(byLabel);
        top.Sort((x, y) => y.Value.CompareTo(x.Value));
        for (int i = 0; i < top.Count && i < 12; i++)
            sb.Append("; ").Append(top[i].Value).Append(' ').Append(top[i].Key);
        return sb.ToString();
    }

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void CountSwitch(int fid, int address)
    {
        DiagSwitches++;
        long key = ((long)fid << 32) | (uint)address;
        NoteSite(DiagSwitchKeys, DiagSwitchHits, key);
    }

    /// <summary>Counts one hit for a key in a bounded site table, open-addressed
    /// on the key. Linear scanning a table this wide would cost more than the
    /// event it measures, and a diagnostic that changes what it measures is
    /// worthless. Returns false when the table is full.</summary>
    private static bool NoteSite(long[] keys, long[] hits, long key)
    {
        uint h = (uint)(key * 2654435761u);
        h ^= h >> 15;
        int slot = (int)(h & (DeoptSiteSlots - 1));
        for (int probe = 0; probe < DeoptSiteSlots; probe++)
        {
            if (keys[slot] == key) { hits[slot]++; return true; }
            if (keys[slot] == -1) { keys[slot] = key; hits[slot] = 1; return true; }
            slot = (slot + 1) & (DeoptSiteSlots - 1);
        }
        return false;
    }

    private static void NoteDeoptPc(long pc)
    {
        if (!NoteSite(DiagDeoptPcs, DiagDeoptHits, pc)) DiagDeoptOverflow++;
    }

    /// <summary>The host-switch sites, heaviest first: (functor, address,
    /// hits). Diagnostic.</summary>
    public static List<(int Fid, int Address, long Hits)> SwitchRanking()
    {
        var r = new List<(int, int, long)>();
        for (int i = 0; i < DiagSwitchKeys.Length; i++)
            if (DiagSwitchKeys[i] >= 0)
                r.Add(((int)(DiagSwitchKeys[i] >> 32), (int)DiagSwitchKeys[i], DiagSwitchHits[i]));
        r.Sort((x, y) => y.Item3.CompareTo(x.Item3));
        return r;
    }

    /// <summary>The deopt sites, heaviest first: (pc, hits). Diagnostic.</summary>
    public static List<(long Pc, long Hits)> DeoptRanking()
    {
        var r = new List<(long, long)>();
        for (int i = 0; i < DiagDeoptPcs.Length; i++)
            if (DiagDeoptPcs[i] >= 0) r.Add((DiagDeoptPcs[i], DiagDeoptHits[i]));
        r.Sort((x, y) => y.Item2.CompareTo(x.Item2));
        return r;
    }

    /// <summary>Which builtins a run leaves the chain for, most first. On
    /// the programs where the tier gains least, the exits and not the hops
    /// are where the time goes (queens 12: 626,930 builtin exits against
    /// 524,030 chains), so this is the list that says what earns
    /// open-coding next.</summary>
    /// <summary>Temp probe: the same ranking with the failing share.</summary>
    public static List<(string Name, int Arity, long Hits, long Fails)> BuiltinFailRanking()
    {
        var r = new List<(string, int, long, long)>();
        foreach (var kv in DiagBuiltinTally)
        {
            string name; int arity;
            try
            {
                var entry = Shumway.Builtins.BuiltinsRegistry.GetById(kv.Key);
                name = entry.Name; arity = entry.Arity;
            }
            catch (System.InvalidOperationException) { name = $"?id{kv.Key}"; arity = -1; }
            DiagBuiltinFailTally.TryGetValue(kv.Key, out long fails);
            r.Add((name, arity, kv.Value, fails));
        }
        r.Sort((x, y) => y.Item3.CompareTo(x.Item3));
        return r;
    }

    public static List<(string Name, int Arity, long Hits)> BuiltinRanking()
    {
        var r = new List<(string, int, long)>();
        foreach (var kv in DiagBuiltinTally)
        {
            string name; int arity;
            try
            {
                var entry = Shumway.Builtins.BuiltinsRegistry.GetById(kv.Key);
                name = entry.Name; arity = entry.Arity;
            }
            // An id with no entry is a bug elsewhere, and losing the ranking
            // to it would hide the very storm it is meant to attribute.
            catch (System.InvalidOperationException) { name = $"?id{kv.Key}"; arity = -1; }
            r.Add((name, arity, kv.Value));
        }
        r.Sort((x, y) => y.Item3.CompareTo(x.Item3));
        return r;
    }

    /// <summary>The delegate entry. <paramref name="address"/> is a marker
    /// payload: 0 for a fresh call, a biased bytecode address for a resume
    /// or a retry.</summary>
    public bool Invoke(Activation engine, int address)
    {
        long t0 = EnterDelegate();
        try { return InvokeCore(engine, address); }
        finally { ExitDelegate(t0); }
    }

    private static long EnterDelegate()
    {
        long t = 0;
#if SHUMWAY_DIAG
        if (_delegateDepth == 0) t = System.Diagnostics.Stopwatch.GetTimestamp();
        _delegateDepth++;
#endif
        return t;
    }

    private static void ExitDelegate(long t0)
    {
#if SHUMWAY_DIAG
        _delegateDepth--;
        if (_delegateDepth == 0)
            DiagDelegateTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
#endif
        _ = t0;
    }

    private bool InvokeCore(Activation engine, int address)
    {
        if (!engine.WasmModeCompatible || engine.HasPendingWakeups)
        {
            // A relink may have moved the code out from under the build:
            // the fallback pc must be live (see IWasmExecutionWorld's
            // translation contract).
            engine.SetPc(address == 0
                ? _world.LiveEntryAddressOf(_functorId)
                : (int)_world.TranslatePcToLive(_functorId, address));
            engine.IlTailCallPending = true;
            // The interpreter must run that pc: as a plain tail call it would
            // dispatch it back through the tier, which refuses it again, forever
            // (a debug session's trail-everything made every call spin).
            engine.SignalIlDeopt();
            return true;
        }
        CountEntry();
        int currentFid = _functorId;
        bool result;
        int pendingPc = int.MinValue;
        bool growTrail = false, growStack = false;
        bool deopted = false;
        using (var cx = _world.BeginChain(engine))
        {
            if (!cx.TryResolve(currentFid, address, out WasmTarget target))
            {
                // No module covers it (evicted under an open marker): run its
                // bytecode this once.
                engine.SetPc(address == 0
                    ? _world.LiveEntryAddressOf(_functorId)
                    : (int)_world.TranslatePcToLive(_functorId, address));
                engine.IlTailCallPending = true;
                engine.SignalIlDeopt();
                return true;
            }
            while (true)
            {
                WasmVerdict v = cx.Call(target);
                NoteAreas(cx, engine);
                if (v == WasmVerdict.Success)
                {
                    int cp = (int)cx.ReadSlot(WasmAbi.ContinuationPc);
                    if (cp == Activation.WakeReturnCp)
                    {
                        // ADR-049: the wake driver returned. Restore the
                        // interrupted goal here, as the interpreter's proceed
                        // would, and go on in the chain when it resumes in a
                        // module. A wakeup queued meanwhile is the
                        // interpreter's to fire at this return.
                        SyncEngine(cx, engine);
                        if (engine.HasPendingWakeups) { result = true; break; }
                        engine.WakeReturn();
                        CountWakeReturn();
                        if (ResumeInChain(cx, engine, engine.P, ref currentFid, ref target,
                                          ref pendingPc, out result))
                            continue;
                        break;
                    }
                    if (Activation.IsResumeMarker(cp)
                        && TryChain(cx, engine, cp, ref currentFid, ref target))
                        continue;
                    result = true;      // the interpreter proceeds at Cp
                    break;
                }
                if (v == WasmVerdict.SuccessTailCall)
                {
                    int pc = (int)cx.ReadSlot(WasmAbi.Pc);
                    if (Activation.IsResumeMarker(pc)
                        && TryChain(cx, engine, pc, ref currentFid, ref target))
                        continue;
                    CountTailExit();
                    // A marker passes through symbolically; a raw bytecode
                    // address is build-space and must move to live space.
                    pendingPc = Activation.IsResumeMarker(pc)
                        ? pc : (int)cx.TranslatePcToLive(pc);
                    result = true;
                    break;
                }
                if (v == WasmVerdict.Deopt)
                {
                    // The module baked this pc when the group was compiled;
                    // a consult since then relinked the program and moved
                    // the code (a stale pc here was the "bytecode
                    // corruption" crash). Translate to the live space.
                    pendingPc = (int)cx.TranslatePcToLive(cx.ReadSlot(WasmAbi.Pc));
                    deopted = true;
                    CountDeopt(pendingPc);
                    // A deopt at an area's limit is a capacity signal, not a
                    // semantic one. The wasm limit sits a margin below the
                    // real array, so the interpreter completes the step
                    // inside that margin and never grows the area — leaving
                    // every later chain to deopt at the same spot (measured:
                    // 108 of tak's 114 entries, all at one pc). Note it here;
                    // the growth runs after the chain closes.
                    growTrail = cx.ReadSlot(WasmAbi.TrailTop) >= cx.ReadSlot(WasmAbi.TrailLimit);
                    growStack = cx.ReadSlot(WasmAbi.StackTop) >= cx.ReadSlot(WasmAbi.StackLimit);
                    CaptureFirstDeoptSlots(cx);
                    CaptureLastGuard(cx);
                    if (DiagGuardPc != 0 && pendingPc == DiagGuardPc)
                        CaptureRestoreGuard(engine, cx);
                    result = true;
                    break;
                }
                if (v == WasmVerdict.Fail)
                {
                    result = false;     // backtracking re-enters via marker BPs
                    break;
                }
                if (v != WasmVerdict.BuiltinRequest)
                    throw new System.InvalidOperationException(
                        $"wasm verdict {v} for functor {currentFid}"
                        // Verdict 99 is DebugLoopGuard: say where it span.
                        + $" (guardCursor={cx.ReadSlot(WasmAbi.DebugGuardCursor)}"
                        + $" guardCount={cx.ReadSlot(WasmAbi.DebugGuardCount)}"
                        + $" metaGuard={cx.ReadSlot(WasmAbi.DiagA)}"
                        + $" metaFid={cx.ReadSlot(WasmAbi.DiagB)}"
                        + $" pc={cx.ReadSlot(WasmAbi.Pc)})");

                long req = cx.ReadSlot(WasmAbi.BuiltinId);
                int builtinId = (int)(uint)req;
                if (builtinId == WasmAbi.WakeRequest)
                {
                    // ADR-049 at a boundary the module reached with a wakeup
                    // it parked: the interrupt the interpreter would arm
                    // there, with the resume pointing back into the module.
                    // When the driver is in this world the chain follows it;
                    // when there is nothing to run, it goes on at the resume.
                    int live = (int)(req >> 32);
                    long resumeSlot = cx.ReadSlot(WasmAbi.Pc);
                    CountWakeInterrupt();
                    SyncEngine(cx, engine);
                    int resume = resumeSlot < 0 ? engine.Cp : (int)resumeSlot;
                    if (engine.TryWakeInterrupt(live, resume))
                    {
                        if (ResumeInChain(cx, engine, Activation.EncodeResumeMarker(
                                Activation.WakeDriverFunctorId, 0),
                                ref currentFid, ref target, ref pendingPc, out result))
                            continue;
                        // The driver runs on bytecode: its entry, not a marker.
                        pendingPc = engine.P;
                        break;
                    }
                    // No hook to run, or no driver linked: what is still
                    // queued is the interpreter's, at the resume's boundary.
                    if (ResumeInChain(cx, engine, resume, ref currentFid, ref target,
                                      ref pendingPc, out result))
                        continue;
                    break;
                }
                if (builtinId == WasmAbi.UnifyCellsRequest)
                {
                    // A get_value whose pair only the engine's unifier
                    // decides: the cells ride the mailbox, the registers are
                    // the head's. The interpreter goes on from the next
                    // instruction, as it does after a =/2 request that woke;
                    // counted under =/2, which it is.
                    int at = (int)cx.ReadSlot(WasmAbi.Cursor);
                    CountBuiltin(UnifyBuiltinId);
                    CountBuiltinCaller(UnifyBuiltinId, cx.OwnerFunctorOf(at));
                    var left = new Cell(cx.ReadSlot(WasmAbi.UnifyLeft));
                    var right = new Cell(cx.ReadSlot(WasmAbi.UnifyRight));
                    SyncEngine(cx, engine);
                    if (!engine.UnifyValues(left, right))
                    {
                        CountBuiltinFail(UnifyBuiltinId);
                        result = false;
                        break;
                    }
                    pendingPc = (int)cx.TranslatePcToLive(at);
                    result = true;
                    break;
                }
                CountBuiltin(builtinId);
                CountRequestReason(cx, builtinId);
                int trim = (int)(req >> 32);
                int ret = (int)cx.ReadSlot(WasmAbi.Cursor);
                // The return address is in the requesting module's build
                // space, and its marker is keyed under the member that owns
                // it -- which, after hops, is not the functor that entered.
                if (ret >= 0) currentFid = cx.OwnerFunctorOf(ret);
                CountBuiltinCaller(builtinId, currentFid);
                // The builtin runs against the engine: adopt the mailbox
                // first, restage after -- managed code may bind, allocate,
                // even replace an area array by growing it.
                SyncEngine(cx, engine);
                var entry = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId);
                // Mirrors the interpreter's CallBuiltin: trim before the impl
                // so any choice point it pushes lands at the trimmed top
                // (execute_builtin, ret -1, never trims).
                if (ret >= 0) engine.TrimEnv(trim);
                engine.CurrentBuiltinId = builtinId;
                // P names the predicate that asks, as it does for a builtin the
                // interpreter runs: the one that entered may be hops behind.
                if (ret >= 0)
                {
                    int back = Activation.EncodeResumeMarker(currentFid, ret);
                    engine.BuiltinReturnPc = back;
                    engine.SetPc(back);
                }
                else
                {
                    int at = (int)cx.ReadSlot(WasmAbi.Pc);
                    engine.BuiltinReturnPc = engine.Cp;
                    engine.SetPc(Activation.EncodeResumeMarker(cx.OwnerFunctorOf(at), at));
                }
                bool ok;
                Profiler.BuiltinEnter(builtinId);
                long tb = BuiltinClockStart();
                Shumway.Core.Diagnostics.BuiltinTally.Note(builtinId, engine.CellsAllocated);
                try { ok = entry.Impl(engine); }
                catch (PrologRuntimeException re)
                {
                    re.StampBuiltin(entry.Name, entry.Arity);
                    throw;
                }
                finally { Profiler.BuiltinExit(builtinId); BuiltinClockStop(tb); }
                if (!ok) { CountBuiltinFail(builtinId); result = false; break; }
                if (ret < 0)
                {
                    // Tail position: proceed. A backtrackable impl that chose
                    // its own resume left IlTailCallPending + Pc; either way
                    // the interpreter's post-delegate handling is right.
                    result = true;
                    break;
                }
                if (engine.HasPendingWakeups)
                {
                    // The builtin bound an attributed variable (the meta-call
                    // hands =/2 through here). ADR-049: the wakeup fires at
                    // the next goal boundary, and boundaries inside the chain
                    // read a Flags word staged at entry -- so the chain
                    // closes here and the interpreter, whose every boundary
                    // checks live state, carries on at the return address.
                    // One exit per wakeup, same as the deopt it replaces.
                    // ADR-049 (point 16): a load in the builtin dropped the
                    // build; it continues in the bytecode it was built from,
                    // wherever the live map has the predicate now.
                    pendingPc = engine.RetiredBuildResolver?.Invoke(engine, currentFid, ret) is int at and >= 0
                        ? at : (int)cx.TranslatePcToLive(ret);
                    result = true;
                    break;
                }
                cx.RefreshFromEngine();
                if (!cx.TryResolve(currentFid, ret, out target))
                    throw new System.InvalidOperationException(
                        $"builtin resume address {ret} unknown to any module");
            }
            CountHops(cx.ReadSlot(WasmAbi.HopCount));
            CountTransfers(cx.ReadSlot(WasmAbi.DispatchCount), cx.ReadSlot(WasmAbi.TransferCount));
            long answered = cx.ReadSlot(WasmAbi.FactAnswered), failed = cx.ReadSlot(WasmAbi.FactFailed),
                 resumed = cx.ReadSlot(WasmAbi.FactResumed);
            if ((answered | failed | resumed) != 0) engine.WasmFactAnswersNoted?.Invoke(answered, failed, resumed);
        }
        // The chain owns the memory-side choice-point stack and lowered _b
        // over it (cut, trust, backtracking between members) without touching
        // the managed IL-CP stack (ReconcileIlChoicePointsToB).
        engine.ReconcileIlChoicePointsToB();
        // After the chain closed (the engine is authoritative again): give
        // the area the room the wasm ran out of, so the next chain stages a
        // bigger image instead of deopting at the same spot.
        if (growTrail) engine.GrowWasmBindingTrail();
        if (growStack) engine.GrowWasmStack();
        if (DiagOrphanScan && engine.FindOrphanAttVar() is int orphan and >= 0)
            throw new System.InvalidOperationException(
                $"orphan AttVar after delegate: fid={_functorId} ({Indicator(_functorId)}) "
                + $"entry-fid={currentFid} ({Indicator(currentFid)}) heap[{orphan}] result={result}: "
                + engine.DumpHeapWindow(orphan, 8));
        if (pendingPc != int.MinValue)
        {
            engine.SetPc(pendingPc);
            engine.IlTailCallPending = true;
            // A deopt resumes at an instruction the interpreter must run.
            // Without this the Call/Execute helper re-dispatches that pc
            // through the tier, and when it is the deopting predicate's own
            // entry the two spin forever.
            if (deopted) engine.SignalIlDeopt();
        }
        return result;
    }

    /// <summary>Makes the engine current, and its side stack with it: the
    /// chain's cuts are settled before managed code reads or pushes a choice
    /// point, or raises.</summary>
    private static void SyncEngine(IWasmChainContext cx, Activation engine)
    {
        cx.SyncEngine();
        engine.ReconcileIlChoicePointsToB();
    }

    /// <summary>Goes on at <paramref name="resume"/> after the host changed the
    /// engine (an interrupt armed, a wake frame restored): in the chain when
    /// it is a marker into this world and the chain guards hold, otherwise
    /// out to the interpreter there -- a proceed when it is the continuation
    /// in CP, a pending tail call for anything else.</summary>
    private static bool ResumeInChain(IWasmChainContext cx, Activation engine, int resume,
                                      ref int currentFid, ref WasmTarget target,
                                      ref int pendingPc, out bool result)
    {
        result = true;
        cx.RefreshFromEngine();
        if (Activation.IsResumeMarker(resume) && TryChain(cx, engine, resume, ref currentFid, ref target))
            return true;
        if (resume != engine.Cp) pendingPc = resume;
        return false;
    }

    /// <summary>Whether the marker can be followed inside the chain: the
    /// functor is in the build this chain captured and the chain guards
    /// hold. The guards are the boundary work the interpreter would have
    /// done: heap watermark (collect at a return boundary), cancellation,
    /// and pending wakeups (only a builtin can queue them mid-chain; they
    /// must drain at the next goal boundary, which the interpreter owns).</summary>
    private static bool TryChain(IWasmChainContext cx, Activation engine, int marker,
                                 ref int currentFid, ref WasmTarget target)
    {
        var (fid, address) = Activation.DecodeResumeMarker(marker);
        // The two ways this can fail are worth telling apart. Foreign means
        // the target simply is not in this chain's module: the chain closes,
        // the interpreter re-dispatches, and another one opens -- the cost the
        // many-modules arc exists to remove, and the only counter that says
        // how much there is to remove. Boundary means the target is here but
        // the host owes work first (a heap collection, a wakeup, a
        // cancellation); that exit stays no matter how modules are arranged.
        if (!cx.TryResolve(fid, address, out WasmTarget t))
        { CountForeignExit(fid); return false; }
        if (cx.ReadSlot(WasmAbi.HeapTop) >= cx.ReadSlot(WasmAbi.HeapWatermark))
        { CountBoundaryExit(); return false; }
        if (engine.IsCancellationRequested || engine.HasPendingWakeups)
        { CountBoundaryExit(); return false; }
        CountSwitch(fid, address);
        currentFid = fid;
        target = t;
        return true;
    }
}
