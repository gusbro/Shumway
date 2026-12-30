using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>
/// Bridges the interpreter's address-keyed <see cref="ITier1Dispatcher"/> to the
/// engine's functor-keyed <see cref="IlPromotionStore"/>. One adapter per query
/// setup: the address map is per-query (re-linked every setup), the store and its
/// promotion state are engine-lifetime.
/// </summary>
internal sealed class Tier1DispatcherAdapter : ITier1Dispatcher
{
    private readonly IlPromotionStore _store;
    private readonly IReadOnlyDictionary<int, CompiledPredicate> _predicatesByAddress;
    private Dictionary<int, CompiledPredicate>? _calleeMap;

    // Per-address answer cache (including null for "nothing to promote here") so the
    // per-Call hot path is a single dictionary probe. Values are the store's
    // engine-lifetime wrappers, not per-query closures.
    private readonly Dictionary<int, Func<Activation, bool>> _dispatchCache = new();

    // The predicates that wait for compiled code, a bundle's or one their
    // calls have not paid for yet, by address: a dispatch of one costs this
    // probe and a count until its code is installed.
    private readonly Dictionary<int, IlPromotionStore.Waiting> _offerCache = new();

    // While a load suspends promotions the dispatch of a predicate with no
    // compiled code has one answer, by address. Null is the bytecode at the
    // address, right whatever the address holds; the answers go when the
    // suspension ends, for the counts to go on.
    private readonly HashSet<int> _suspendedNulls = new();

    // The store's static epoch when this query's program view was built, or
    // was last given every change since (Relinked).
    private int _viewEpoch;

    // Predicates a load in this query linked into its view as they are now,
    // changed after _viewEpoch.
    private HashSet<int>? _relinked;

    // The activation this query runs on: a dynamic predicate's snapshot is
    // linked into its code space when it promotes (ADR-054).
    private readonly Activation? _engine;

    /// <summary>A load in this query linked <paramref name="functorIds"/>
    /// into its code as they are now (ADR-015, amendment 2026-12-03): what was
    /// taken from the view goes, and the view counts as new once every
    /// predicate changed since it was built is one of those. A predicate the
    /// load removed keeps its old code mapped in the view, and never
    /// promotes from it.</summary>
    internal void Relinked(HashSet<int> functorIds)
    {
        (_relinked ??= new HashSet<int>()).UnionWith(functorIds);
        _calleeMap = null;
        _addressByFid = null;
        _spanStarts = null;
        _spanPreds = null;
        _dispatchCache.Clear();
        _offerCache.Clear();
        if (_store.ChangedOnlyAmong(_viewEpoch, _relinked))
        {
            _viewEpoch = _store.StaticEpoch;
            _relinked.Clear();
        }
    }

    public bool CompiledCodeWakesAt(int functorId)
        => !Shumway.Compiler.Il.IlPredicateCompiler.DebugMode
           && _store.Wasm is not { Enabled: true } && !_store.IsBound(functorId);

    public Tier1DispatcherAdapter(
        IlPromotionStore store,
        IReadOnlyDictionary<int, CompiledPredicate> predicatesByAddress,
        Activation? engine = null)
    {
        _store = store;
        _predicatesByAddress = predicatesByAddress;
        _viewEpoch = store.StaticEpoch;
        _engine = engine;
    }

    /// <summary>A debug evaluation's query runs its wasm-covered predicates
    /// on bytecode and promotes none to wasm (IL is unaffected: ADR-035's
    /// per-predicate rule stands). The browser evaluates on a pool thread
    /// while the stop holds the engine thread, and entering or promoting a
    /// wasm module there waits on that thread until the evaluation times
    /// out.</summary>
    public bool WasmSuspended { get; init; }

    /// <summary>ADR-041, fact tables: what the dispatch of a predicate of
    /// facts alone runs (<see cref="DynamicCodePatcher.FactDispatch"/>);
    /// null for any other predicate.</summary>
    public Func<Activation, int, int, Func<Activation, bool>?>? FactDispatch { get; init; }

    /// <summary>ADR-056, amendment: the bare name of each predicate of a
    /// library without a module directive, to its module's functor. The link
    /// resolves a call by that name through it, and so does the compiler's
    /// view of the callees: without it a caller is refused as calling an
    /// undefined predicate.</summary>
    public IReadOnlyDictionary<int, int>? BareAliases { get; init; }

    private bool SuspendsWasm(int functorId)
        => WasmSuspended && _store.Wasm is { } wasm && wasm.Covers(functorId);

    public Func<Activation, int, bool>? ResolveRetiredResume(int functorId)
        => _store.TryGetRetiredResumeWrapper(functorId);

    // Functor-keyed view for IL CanCompile's callee inspection. Built lazily: only a
    // dispatch that reaches a compile decision needs it, which the store asks
    // through this provider.
    private Func<IReadOnlyDictionary<int, CompiledPredicate>>? _calleeMapProvider;
    private Func<IReadOnlyDictionary<int, CompiledPredicate>> CalleeMapProvider
        => _calleeMapProvider ??= () => CalleeMap;

    private Dictionary<int, CompiledPredicate> CalleeMap
    {
        get
        {
            if (_calleeMap is null)
            {
                _calleeMap = new Dictionary<int, CompiledPredicate>(_predicatesByAddress.Count);
                foreach (var (addr, pred) in _predicatesByAddress)
                    if (_engine is null || !PrologEngine.IsUnlinkedEntry(_engine, addr))
                        _calleeMap[pred.FunctorId] = pred;
                // Versions of one predicate: the entry names the last one.
                if (StableEntries is { } stable)
                    foreach (var (fid, entry) in stable)
                        if (PrologEngine.IsUnlinkedEntry(_engine!, entry)) _calleeMap.Remove(fid);
                        else if (_predicatesByAddress.TryGetValue(entry, out var last) && last.FunctorId == fid)
                            _calleeMap[fid] = last;
                if (BareAliases is { } aliases)
                    foreach (var (bare, target) in aliases)
                        if (_calleeMap.TryGetValue(target, out var pred)) _calleeMap.TryAdd(bare, pred);
            }
            return _calleeMap;
        }
    }

    public Func<Activation, int, bool>? ResolveByFunctorId(int functorId)
        => SuspendsWasm(functorId) ? null : _store.TryGetResumeWrapper(functorId);

    public Func<Activation, int, bool>? ResolveCallByFunctorId(int functorId)
        => _store.CallsStayInterpreted && AddressOfFunctor(functorId) >= 0
            ? null : ResolveByFunctorId(functorId);

    public Func<Activation, int, bool>? TakeOfferedCode(int functorId)
        => _store.InstallOffered(functorId) ? _store.TryGetResumeWrapper(functorId) : null;

    // Built on the first miss only: a CallIl site losing its delegate is an
    // eviction between queries, not a per-dispatch event.
    private Dictionary<int, int>? _addressByFid;

    public bool IsPredicateEntry(int address) => _predicatesByAddress.ContainsKey(address);

    // Call site -> the predicate whose code holds it (null: none), filled on
    // first use; the predicates' spans, sorted by address, for the lookup.
    // While that predicate waits for its code a credit is this probe and a
    // count.
    private readonly Dictionary<int, SiteCaller?> _callerBySite = new();

    private sealed class SiteCaller
    {
        public required CompiledPredicate Caller;
        public IlPromotionStore.Waiting? Waits;
    }
    private int[]? _spanStarts;
    private CompiledPredicate[]? _spanPreds;

    public void CreditCaller(int sitePc)
    {
        if (!_callerBySite.TryGetValue(sitePc, out var site))
            _callerBySite[sitePc] = site =
                PredicateContaining(sitePc) is { } holder ? new SiteCaller { Caller = holder } : null;
        if (site is null) return;
        if (site.Waits is { } waiting)
        {
            if (!_store.Tick(waiting)) return;
            site.Waits = null;
        }
        var caller = site.Caller;
        int functorId = caller.FunctorId;
        if (_store.TryGet(functorId) is not null || _store.IsUnpromotable(functorId)) return;
        if (SuspendsWasm(functorId)) return;
        // Counted as a dispatch of the caller, the way OnDispatch counts one:
        // the wasm tier first, then IL. A bundle's offer counts its
        // predicate's dispatches alone, and the predicate is never compiled
        // here as well.
        if (!WasmSuspended && _store.Wasm is { Enabled: true } wasm)
        {
            int addr = AddressOfFunctor(functorId);
            if (addr >= 0) wasm.RecordDispatch(functorId, caller, addr, _engine, _viewEpoch);
            return;
        }
        if (_store.HasOffers && _store.HasOffer(functorId)) return;
        _store.RecordInvocation(functorId, caller, CalleeMapProvider, _viewEpoch, out _, out var waits);
        site.Waits = waits;
    }

    private CompiledPredicate? PredicateContaining(int pc)
    {
        if (_spanStarts is null)
        {
            var starts = new List<int>(_predicatesByAddress.Count);
            foreach (var (addr, _) in _predicatesByAddress) starts.Add(addr);
            starts.Sort();
            _spanStarts = starts.ToArray();
            _spanPreds = new CompiledPredicate[_spanStarts.Length];
            for (int i = 0; i < _spanStarts.Length; i++)
                _spanPreds[i] = _predicatesByAddress[_spanStarts[i]];
        }
        int idx = System.Array.BinarySearch(_spanStarts, pc);
        if (idx < 0) idx = ~idx - 1;
        if (idx < 0) return null;
        var pred = _spanPreds![idx];
        return pc < _spanStarts[idx] + pred.Bytecode.Length ? pred : null;
    }

    // The entry of each predicate a goal loaded again. The view maps several
    // addresses to one: its entry, its versions, and those an earlier query
    // left in the program.
    private Dictionary<int, int>? StableEntries => (_engine?.HostChainTable as DynChainTable)?.StableEntries;

    public int AddressOfFunctor(int functorId)
    {
        if (_addressByFid is null)
        {
            _addressByFid = new Dictionary<int, int>(_predicatesByAddress.Count);
            foreach (var (addr, pred) in _predicatesByAddress)
                _addressByFid[pred.FunctorId] = addr;
            // Versions of one predicate: the code is where the entry jumps to.
            if (StableEntries is { } stable && _engine!.CurrentProgram is { } program)
                foreach (var (fid, entry) in stable)
                {
                    int at = BytecodeIO.ReadInt32(program, entry + 1);
                    if (_predicatesByAddress.TryGetValue(at, out var last) && last.FunctorId == fid)
                        _addressByFid[fid] = at;
                }
        }
        return _addressByFid.TryGetValue(functorId, out int a) ? a : -1;
    }

    // A predicate loaded again is called through its entry, the jump to its
    // version: a later load retargets the jump and the version's bytes are
    // recycled, so a call site never names a version.
    public int EntryOfFunctor(int functorId)
        => StableEntries is { } stable && stable.TryGetValue(functorId, out int entry)
            ? entry : AddressOfFunctor(functorId);

    // The store's eviction stamp this cache was built against. Eviction cannot reach
    // wrappers already cached here by address, and a stale wrapper serving an evicted
    // dynamic snapshot violates the logical update view — so one int compare per
    // dispatch, cache dropped wholesale when the stamp moved (evictions are rare).
    private int _evictionStampSeen;

    public Func<Activation, bool>? OnDispatch(int targetAddress)
    {
        // A tracer is attached: every call runs its bytecode, and none counts
        // toward a promotion.
        if (_store.CallsStayInterpreted) return null;
        if (_evictionStampSeen != _store.EvictionStamp)
        {
            _dispatchCache.Clear();
            _offerCache.Clear();
            _evictionStampSeen = _store.EvictionStamp;
        }
        if (_suspendedNulls.Count > 0)
        {
            if (!_store.PromotionsSuspended) _suspendedNulls.Clear();
            else if (_suspendedNulls.Contains(targetAddress)) return null;
        }
        if (_dispatchCache.TryGetValue(targetAddress, out var cached)) return cached;
        if (_offerCache.TryGetValue(targetAddress, out var waiting))
        {
            if (!_store.Tick(waiting)) return null;
            _offerCache.Remove(targetAddress);
        }

        // No predicate at this address (launcher stub, unindexed clause body),
        // or one a load in this query removed.
        if (!_predicatesByAddress.TryGetValue(targetAddress, out var pred)
            || (_engine is not null && PrologEngine.IsUnlinkedEntry(_engine, targetAddress)))
        {
            _dispatchCache[targetAddress] = null!;
            return null;
        }

        int functorId = pred.FunctorId;

        if (SuspendsWasm(functorId))
        {
            _dispatchCache[targetAddress] = null!;
            return null;
        }

        var existing = _store.TryGetDispatchWrapper(functorId);
        if (existing is not null)
        {
            _dispatchCache[targetAddress] = existing;
            return existing;
        }

        // A site the linker would have made bytecode-only, had it linked
        // with the tiers as they are now. After jit_compile(off) in a
        // running query every site of the program is one, and each paid the
        // whole of this method at every call, for the same null.
        if (_store.StaysOnBytecode(functorId, pred))
        {
            _dispatchCache[targetAddress] = null!;
            return null;
        }

        // The wasm tier counts the same dispatches; its install lands in the
        // store's table, so the wrapper below is the ordinary one.
        if (!WasmSuspended && _store.Wasm is { Enabled: true } wasm)
        {
            if (wasm.RecordDispatch(functorId, pred, targetAddress, _engine, _viewEpoch, out bool wasmSettled) is not null)
            {
                var wrappedWasm = _store.TryGetDispatchWrapper(functorId)!;
                _dispatchCache[targetAddress] = wrappedWasm;
                return wrappedWasm;
            }
            // The same settled null as the IL store's below; the predicate is
            // hot for the indexing profile by then.
            if (wasmSettled)
            {
                _dispatchCache[targetAddress] = null!;
                return null;
            }
        }

        // ADR-041, fact tables: a predicate of facts alone is answered from
        // its table and no snapshot is compiled for it. Not with a wasm
        // tier, whose modules call the snapshot from inside.
        if (_engine is not null && _store.Wasm is not { Enabled: true }
            && FactDispatch?.Invoke(_engine, functorId, targetAddress) is { } facts)
        {
            _dispatchCache[targetAddress] = facts;
            return facts;
        }

        _store.WholeDispatches++;

        // A bundle's compiled code waits for the predicate to be hot.
        if (_store.TryGetOffer(functorId) is { } offer)
        {
            if (!_store.Tick(offer))
            {
                // Not past a wasm tier, which counts the same dispatches first.
                if (_store.Wasm is not { Enabled: true }) _offerCache[targetAddress] = offer;
                return null;
            }
            if (_store.TryGetDispatchWrapper(functorId) is { } wrappedOffer)
            {
                _dispatchCache[targetAddress] = wrappedOffer;
                return wrappedOffer;
            }
        }

        // Already-rejected predicates (dynamic / oversized / layout-excluded) are the
        // majority of dispatches in a real program; without this early-out each would
        // pay RecordInvocation's full entry sequence on every call.
        if (_store.IsUnpromotable(functorId))
        {
            _dispatchCache[targetAddress] = null!;
            return null;
        }

        // A null answer is cached only when it holds for the rest of this view
        // (a dynamic predicate with no snapshot this query is the common one:
        // a parser asks its empty pushback predicate at every character).
        // Below the threshold or with a compile in flight the next call may
        // promote, so nothing is cached.
        long suspendedBefore = _store.SuspendedRecords;
        var fresh = _store.RecordInvocation(functorId, pred, CalleeMapProvider, _viewEpoch, out bool settled,
            out var waits);
        if (fresh is null)
        {
            if (settled) _dispatchCache[targetAddress] = null!;
            else if (waits is not null) _offerCache[targetAddress] = waits;
            else if (_store.SuspendedRecords != suspendedBefore) _suspendedNulls.Add(targetAddress);
            return null;
        }
        var wrappedFresh = _store.TryGetDispatchWrapper(functorId)!;
        _dispatchCache[targetAddress] = wrappedFresh;
        return wrappedFresh;
    }
}
