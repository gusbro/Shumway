using System.Collections.Generic;

namespace Shumway.Core;

// setup_call_cleanup/3 support (ADR-040 Tier-1). A "cleanup handler" ties a
// Cleanup goal, keyed by an integer Ref, to the choice-point level at which
// setup_call_cleanup registered it. When that scope is discarded without the
// prelude's own synchronous fire having run — an external cut past it, an
// exception unwinding from below, or the query being torn down — the engine
// enqueues the Ref so the interpreter runs the cleanup at its next safe point
// (modelled on the wakeup drain). Every fire claims the Ref first
// (ClaimCleanup) and only the first claim succeeds, so a redundant enqueue is
// harmless.
//
// Not in the dynamic database: a clause asserted and retracted per call costs a
// compile, and each retract under a deep stack walked the stack.
public sealed partial class Activation
{
    private struct CleanupHandler
    {
        public int Level;      // the choice-point pointer (_b) at registration
        public int Ref;        // key into _cleanupCopies
        public bool Enqueued;  // already moved to the pending-run queue
        public Cell Live;      // the live Cleanup term (dereffed cell) — an
                               // async fire runs this, so its bindings reach
                               // the caller (test: scc(true, scc(...), Y=3), !
                               // must leave Y=3). A GC root — see
                               // MarkCleanupRoots.
    }

    private List<CleanupHandler>? _cleanupHandlers;
    private List<(int Ref, Cell Live, bool UseLive)>? _pendingCleanupRefs;
    // The drains in progress, innermost last, each with the entries that were
    // queued when it began. A cut inside a cleanup drains what that cleanup's
    // own scopes queued at once, but never an outer drain's entries: those run
    // in that drain's order, and a ball one of them throws must not cut the
    // outer drain short and lose the rest.
    private List<List<(int Ref, Cell Live, bool UseLive)>>? _cleanupDrains;
    private int _nextCleanupRef = 1;

    // Each registered cleanup's copy, by Ref, until a fire claims it: what an
    // exception unwind or the teardown runs, the heap below the catcher being
    // gone. Off the heap: an image, a term of the embedding layer, or a boxed
    // atomic cell. The entry is the exactly-once guard.
    private Dictionary<int, object>? _cleanupCopies;

    /// <summary>Marks the live Cleanup terms as heap roots. A handler holds its
    /// goal so an async fire runs the real term and its bindings reach the
    /// caller; nothing else need reference it, so without this the collector
    /// frees the goal out from under a handler that has not fired yet.</summary>
    internal void MarkCleanupRoots()
    {
        if (_cleanupHandlers is { } hs)
            foreach (var h in hs) GcMarkReferents(h.Live);
        if (_pendingCleanupRefs is { } ps)
            foreach (var p in ps) GcMarkReferents(p.Live);
        if (_cleanupDrains is { } ds)
            foreach (var d in ds)
                foreach (var p in d) GcMarkReferents(p.Live);
    }

    /// <summary>Relocates those same Cleanup terms.</summary>
    internal void RelocateCleanupRoots(System.Func<Cell, Cell> relocate)
    {
        if (_cleanupHandlers is { } hs)
            for (int i = 0; i < hs.Count; i++)
            {
                var h = hs[i];
                h.Live = relocate(h.Live);
                hs[i] = h;
            }
        if (_pendingCleanupRefs is { } ps) RelocatePending(ps, relocate);
        if (_cleanupDrains is { } ds)
            foreach (var d in ds) RelocatePending(d, relocate);
    }

    private static void RelocatePending(List<(int Ref, Cell Live, bool UseLive)> ps,
                                        System.Func<Cell, Cell> relocate)
    {
        for (int i = 0; i < ps.Count; i++)
        {
            var (r, live, useLive) = ps[i];
            ps[i] = (r, relocate(live), useLive);
        }
    }

    /// <summary>Registers a cleanup handler at the current choice-point level and
    /// returns its Ref. <paramref name="liveCleanup"/> is the cleanup term's
    /// dereffed cell, which the async fire paths run so bindings survive;
    /// <paramref name="copy"/> is its copy, which <see cref="ClaimCleanup"/>
    /// hands to the first fire.</summary>
    public int RegisterCleanupHandler(Cell liveCleanup, object copy)
    {
        _cleanupHandlers ??= new List<CleanupHandler>();
        // Registration order is usually level order too, and saying so lets
        // the cut hook below find its range instead of walking everyone.
        if (_cleanupHandlers.Count == 0) _cleanupLevelsSorted = true;
        else if (_b < _cleanupHandlers[^1].Level) _cleanupLevelsSorted = false;
        int r = _nextCleanupRef++;
        _cleanupHandlers.Add(new CleanupHandler
            { Level = _b, Ref = r, Enqueued = false, Live = liveCleanup });
        (_cleanupCopies ??= new Dictionary<int, object>())[r] = copy;
        ResetCutQuickFloor();
        return r;
    }

    /// <summary>Claims the cleanup <paramref name="refId"/> for the one fire it
    /// gets: drops its handler, so no cut or teardown enqueues it again, and
    /// hands over its copy. True the first time, false once a fire has claimed
    /// it.</summary>
    public bool ClaimCleanup(int refId, out object? copy)
    {
        ForgetCleanupHandler(refId);
        if (_cleanupCopies is { } copies && copies.TryGetValue(refId, out copy))
        {
            copies.Remove(refId);
            return true;
        }
        copy = null;
        return false;
    }

    // The atoms of the copies not claimed yet: nothing else holds them.
    private void MarkCleanupCopyAtoms(AtomMarkSet set)
    {
        if (_cleanupCopies is not { } copies) return;
        foreach (object copy in copies.Values)
        {
            if (copy is IAtomHolder holder) holder.MarkAtoms(set);
            else if (copy is Cell { Tag: Tag.Atom } atom) set.Add(atom.AsAtomId);
        }
    }

    // Drops a handler a fire claimed, so it can never fire again.
    private void ForgetCleanupHandler(int refId)
    {
        if (_cleanupHandlers is null) return;
        for (int i = _cleanupHandlers.Count - 1; i >= 0; i--)
            if (_cleanupHandlers[i].Ref == refId)
            {
                _cleanupHandlers.RemoveAt(i);
                if (_cleanupHandlers.Count == 0) _cleanupLevelsSorted = true;
                ResetCutQuickFloor();
                return;
            }
    }

    /// <summary>Cut hook: enqueue every handler whose registration level is at or
    /// above the cut barrier — Goal's choice points sit strictly above the
    /// registration level, so a cut to <c>barrier &lt;= Level</c> discards the
    /// whole setup_call_cleanup continuation without a backtrack into it. Cheap
    /// no-op when no handlers are live.</summary>
    /// <summary><paramref name="heapIntact"/> discriminates the trigger: a
    /// cut discards choice points but leaves the heap alone, so the fire may
    /// run the live Cleanup cell (bindings reach the caller); an exception
    /// unwind truncates the heap below the catcher, so the live cell may
    /// point at reclaimed memory and the fire must use the handler's copy
    /// instead.</summary>
    public void FireCleanupsAbove(int barrier, bool heapIntact = true)
    {
        if (_cleanupHandlers is null || _cleanupHandlers.Count == 0) return;
        // Only handlers at or above the barrier can fire, and a cut asks that
        // question far more often than it gets a yes. Walking every live
        // handler each time made a nest of setup_call_cleanup quadratic:
        // 4,000 deep spent 25,749,670 steps in this loop, about 1.6n^2.
        //
        // Registration level rises with registration order unless something
        // registers after backtracking below an older handler, which is
        // noticed as it happens; while that holds, the handlers that can fire
        // are a suffix and binary search finds where it starts.
        //
        // From the youngest down: the order they are enqueued in is the order
        // they run in, and a scope opened inside another registered after it,
        // so the inner cleanup runs before the outer.
        for (int i = _cleanupHandlers.Count - 1, first = FirstCleanupAtOrAbove(barrier);
             i >= first; i--)
        {
            CleanupHandler h = _cleanupHandlers[i];
            if (!h.Enqueued && h.Level >= barrier)
            {
                h.Enqueued = true;
                _cleanupHandlers[i] = h;
                (_pendingCleanupRefs ??= new()).Add((h.Ref, h.Live, heapIntact));
            }
        }
    }

    /// <summary>The first handler that could match a barrier: the start of the
    /// suffix when levels are in order, and the whole list when they are
    /// not.</summary>
    private int FirstCleanupAtOrAbove(int barrier)
    {
        if (!_cleanupLevelsSorted) return 0;
        int lo = 0, hi = _cleanupHandlers!.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_cleanupHandlers[mid].Level < barrier) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>True while the handlers' levels are non-decreasing, so the
    /// ones a barrier can reach form a suffix. Cleared when a registration
    /// breaks it and restored when the list empties.</summary>
    private bool _cleanupLevelsSorted = true;

    /// <summary>Teardown hook: enqueue every remaining handler (the query ended,
    /// or the caller stopped asking with choice points still live).</summary>
    public void FireAllRemainingCleanups()
    {
        if (_cleanupHandlers is null) return;
        for (int i = _cleanupHandlers.Count - 1; i >= 0; i--)   // inner first
        {
            CleanupHandler h = _cleanupHandlers[i];
            if (!h.Enqueued)
            {
                h.Enqueued = true;
                _cleanupHandlers[i] = h;
                // Teardown: the query is over — engine state may be
                // arbitrary, run the stable copy.
                (_pendingCleanupRefs ??= new()).Add((h.Ref, h.Live, false));
            }
        }
    }

    /// <summary>Set by the bytecode interpreter: runs the cleanups a cut
    /// enqueued, as its own cut instructions do after <see cref="Cut"/>.
    /// Compiled code holds only the activation.</summary>
    internal Action? Tier1CleanupFlusher { get; set; }

    // A cut that discarded a setup_call_cleanup/3 scope runs its cleanup
    // before the goal after the cut, in compiled code as in bytecode: the
    // cleanup's bindings and effects are that goal's to see.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void FlushCleanupsAfterCut()
    {
        if (HasPendingCleanups) Tier1CleanupFlusher?.Invoke();
    }

    // The lowest barrier a cut reaches without firing a handler: one above
    // the highest handler's level, since Cut fires the ones at or above its
    // barrier. -1 with none.
    private int CleanupFloor
        => _cleanupHandlers is not { Count: > 0 } hs ? -1
            : _cleanupLevelsSorted ? hs[hs.Count - 1].Level + 1 : int.MaxValue;

    /// <summary>WasmAbi.CleanupReach: zero when no cut reaches a cleanup,
    /// else one more than <see cref="CleanupFloor"/>; everything when a
    /// cleanup is already queued, which the next cut on the host runs.</summary>
    internal int WasmCleanupReach
    {
        get
        {
            if (HasPendingCleanups) return int.MaxValue;
            int floor = CleanupFloor;
            return floor == int.MaxValue ? floor : floor + 1;
        }
    }

    public bool HasCleanupHandlers => _cleanupHandlers is { Count: > 0 };
    public bool HasPendingCleanups => _pendingCleanupRefs is { Count: > 0 };

    /// <summary>Starts a drain: it takes every entry queued now, and
    /// <see cref="TryPopPendingCleanup"/> pops from those until
    /// <see cref="EndCleanupDrain"/>. False, and no drain, with nothing
    /// queued.</summary>
    public bool BeginCleanupDrain()
    {
        if (_pendingCleanupRefs is not { Count: > 0 } q) return false;
        (_cleanupDrains ??= new()).Add(q);
        _pendingCleanupRefs = null;
        return true;
    }

    /// <summary>Ends the innermost drain. What it did not run (it was cut
    /// short by an error of the machine itself) goes back to the queue,
    /// ahead of what was queued since.</summary>
    public void EndCleanupDrain()
    {
        var d = _cleanupDrains![^1];
        _cleanupDrains.RemoveAt(_cleanupDrains.Count - 1);
        if (d.Count == 0) return;
        if (_pendingCleanupRefs is { } q) d.AddRange(q);
        _pendingCleanupRefs = d;
    }

    /// <summary>Pops one pending cleanup in queue order, from the innermost
    /// drain's entries while one runs: a single cut discarding nested scc
    /// scopes enqueues inside-out, so FIFO fires the inner cleanup before the
    /// outer (WG17 `innerouter`). Fails when there is none; the drain loops
    /// on this.</summary>
    public bool TryPopPendingCleanup(
        out int refId, out Cell liveCleanup, out bool useLive)
    {
        var from = _cleanupDrains is { Count: > 0 } ds ? ds[^1] : _pendingCleanupRefs;
        if (from is null || from.Count == 0)
        {
            refId = 0;
            liveCleanup = default;
            useLive = false;
            return false;
        }
        (refId, liveCleanup, useLive) = from[0];
        from.RemoveAt(0);
        return true;
    }
}
