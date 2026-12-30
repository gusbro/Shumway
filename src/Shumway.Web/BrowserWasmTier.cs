using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Text;
using Shumway.Compiler.Il;
using Shumway.Compiler.Wam;
using Shumway.Compiler.Wasm;
using Shumway.Core;
using Shumway.Embedding;

namespace Shumway.Web;

/// <summary>The browser's wasm execution world: the engine's modules, each
/// pinned and registered lazily per thread (with threads on, every worker
/// has its own function table; only the memory is shared), resolving through
/// one resume table whose rows are pinned in place. A chain pins the engine
/// arrays once, fills the pinned mailbox once, and every call is a raw hop
/// through this thread's table; a marker of a sibling module is a tail call
/// inside wasm. All C# here runs MONO-INTERPRETED, which is why per-entry
/// work is hoisted into the chain open/close.</summary>
internal sealed class BrowserWasmWorld : IWasmExecutionWorld
{
    /// <summary>The settings of the session this world's engine belongs to:
    /// the form its builds compile to.</summary>
    internal WasmTierSettings Settings { get; init; } = new();

    private readonly WasmResumeTable _table = new();
    private readonly WasmModuleRegistry _modules;

    // Timing split for the probe: ticks inside raw calls vs staging
    // (BeginChain + RefreshFromEngine). Process-wide diagnostics.
    internal static long DiagCallTicks, DiagStageTicks;

    /// <summary>Wall time inside the per-thread module registration
    /// (compile + instantiate + addFunction). Diagnostic.</summary>
    internal static long DiagRegisterTicks;

    /// <summary>One registered module: pinned patched bytes and the
    /// per-thread table index. Never removed (a chain may be inside), and
    /// registered functions are never unregistered.</summary>
    private sealed record Registration(byte[] PinnedModule, ThreadLocal<int> Index);

    // Indexed by module id.
    private readonly List<Registration> _registrations = new();

    // The sessions of a page install the same modules (the stdlib's, a
    // library's): they register from one pinned copy of each.
    private static readonly SharedByteArrays PinnedModules = new();

    // The fact module (WasmAbi.FactsModule): one pinned copy for the page,
    // registered once in each thread's table, whatever the world.
    private static readonly Lazy<byte[]> FactsModule = new(() =>
    {
        byte[] module = WasmPredicateCompiler.CompileFactsModule(shared: true);
        byte[] p = GC.AllocateArray<byte>(module.Length, pinned: true);
        module.CopyTo(p, 0);
        return p;
    });

    private static readonly ThreadLocal<int> FactsIndex = new(() =>
    {
        byte[] pinned = FactsModule.Value;
        int at = (int)(nint)Marshal.UnsafeAddrOfPinnedArrayElement(pinned, 0);
        long t0 = Stopwatch.GetTimestamp();
        int i = WebShumwayApp.WasmRegister(at, pinned.Length);
        DiagRegisterTicks += Stopwatch.GetTimestamp() - t0;
        if (i < 0)
            throw new WasmRegisterException(
                "the module that reads fact tables did not register."
                + " See the browser console for the reason.");
        return i;
    });

    // The rows the modules read, pinned where the table keeps them; repinned
    // when the table grows (an install, never mid-call).
    private long[]? _pinnedRows;
    private GCHandle _rowsPin;
    private long _rowsPinAddr;

    // moduleId -> this thread's table index, -1 where not registered here.
    // Filled at each staging: registering is per thread and costs a compile,
    // so it happens the first time a thread stages a chain over the module,
    // not at install.
    // Covered is how many modules the map is known to be complete for, so a
    // staging that installed nothing does not walk them all again.
    private sealed class ThreadIndex
    {
        public int[] Map = null!;
        public long Address;
        public int Covered;
        // This thread's table index of the fact module, -1 until asked.
        public int Facts = -1;
    }

    private readonly ThreadLocal<ThreadIndex> _moduleIndex = new(() =>
    {
        var a = GC.AllocateArray<int>(16, pinned: true);
        Array.Fill(a, -1);
        return new ThreadIndex
        {
            Map = a, Address = (long)(nint)Marshal.UnsafeAddrOfPinnedArrayElement(a, 0),
        };
    });

    /// <summary>The meta-call observer, made once: a method group is a new
    /// delegate each time it is converted, and staging set it per crossing.
    /// </summary>
    internal System.Action<object?, int, int, int, int, bool, int, int> MetaObserver
        => _metaObserver ??= _modules.NoteMetaResolution;
    private System.Action<object?, int, int, int, int, bool, int, int>? _metaObserver;

    public BrowserWasmWorld()
    {
        _modules = new WasmModuleRegistry(_table);
        WasmBuiltinMarkers.Publish(_table);
    }

    // (fid -> live linked address) after a relink; null until one happens.
    // Reference-swapped at a boundary tick, read lock-free by chains.
    private volatile IReadOnlyDictionary<int, int>? _liveByFid;

    public void RefreshLiveAddresses(IReadOnlyDictionary<int, int> liveByFid)
        => _liveByFid = liveByFid;

    public int LiveEntryAddressOf(int functorId)
        => _liveByFid is { } live && live.TryGetValue(functorId, out int at)
            ? at : EntryAddressOf(functorId);

    public long TranslatePcToLive(int functorId, long buildPc)
        => _modules.TranslatePcToLive(functorId, buildPc, _liveByFid);

    /// <summary>The id the next install will get: what a module has to be
    /// compiled against, since the id is baked into its probes.</summary>
    public int NextModuleId => _table.ModuleCount;

    public int ModuleCount => _table.ModuleCount;

    /// <summary>Rows in the resume table (markers it can answer for).</summary>
    public int ResumeRows => _table.Length;

    /// <summary>Wasm bytes handed to the browser, all modules.</summary>
    public long ModuleBytes { get; private set; }

    public IReadOnlyList<int> InstallGroup(byte[] module,
        IReadOnlyDictionary<int, int> entryCursorByFid,
        IReadOnlyDictionary<int, int> cursorByAddress,
        IReadOnlyDictionary<int, int> entryAddressByFid,
        int registerDemand,
        IEnumerable<(int Caller, int Callee)> callEdges)
    {
        byte[] pinned = PinnedModules.Share(WasmSharedMemory.Patch(module), static patched =>
        {
            byte[] p = GC.AllocateArray<byte>(patched.Length, pinned: true);
            patched.CopyTo(p, 0);
            return p;
        });
        var index = new ThreadLocal<int>(() =>
        {
            int at = (int)(nint)Marshal.UnsafeAddrOfPinnedArrayElement(pinned, 0);
            long t0 = Stopwatch.GetTimestamp();
            int i = WebShumwayApp.WasmRegister(at, pinned.Length);
            DiagRegisterTicks += Stopwatch.GetTimestamp() - t0;
            if (i < 0)
                throw new WasmRegisterException(
                    $"the module ({pinned.Length} bytes) did not register"
                    + " — see the browser console for the engine's reason");
            return i;
        });
        // Eagerly on the installing thread: a module the browser refuses (a
        // V8 size limit, say — a giant jit_compile(all) group) must fail
        // here, where the caller can fall back to bytecode and report,
        // never inside some later user query's first chain call. Every pool
        // thread is the same kind of worker, so this thread's verdict
        // stands for the others. Registering before minting the id keeps a
        // refused module out of the registry altogether.
        _ = index.Value;
        var m = _modules.Install(entryCursorByFid, cursorByAddress, entryAddressByFid,
                                 registerDemand, callEdges, out var displaced,
                                 WasmCpsLayout.FunctionOfCursor(module));
        if (m.Id != _registrations.Count)
            throw new InvalidOperationException("module id out of step with registrations");
        _registrations.Add(new Registration(pinned, index));
        ModuleBytes += pinned.Length;
        return displaced;
    }

    public IReadOnlyList<int> Evict(IEnumerable<int> functorIds) => _modules.Evict(functorIds);

    /// <summary>ADR-054: out of new calls, kept for the calls running in it.
    /// </summary>
    public bool Retire(int functorId) => _modules.Retire(functorId);

    public bool Contains(int functorId) => _modules.Contains(functorId);

    public bool TryResolve(int functorId, int address, out WasmTarget target)
        => _modules.TryResolve(functorId, address, out target);

    public int EntryAddressOf(int functorId) => _modules.EntryAddressOf(functorId);

    public IWasmChainContext BeginChain(Activation engine)
    {
        if (_table.ModuleCount == 0)
            throw new InvalidOperationException("no module installed");
        // An engine's outermost chain is kept between its entries, pins and
        // all, so an entry does not pin twenty arrays and free them again. A
        // nested entry finds it open and gets one of its own, as before.
        if (engine.WasmChainCache is not ChainKeeper keeper || keeper.World != this)
        {
            if (engine.WasmChainCache is ChainKeeper other)
            {
                // Another world's: dropping it while its chain runs would let
                // its finalizer unpin arrays a module is writing to.
                if (other.Chain is { IsOpen: true })
                    return new Chain(this, engine, kept: false);
                other.Release();
            }
            keeper = new ChainKeeper(this);
            engine.WasmChainCache = keeper;
        }
        if (keeper.Chain is not { } chain)
            return keeper.Chain = new Chain(this, engine, kept: true);
        return chain.TryReopen() ? chain : new Chain(this, engine, kept: false);
    }

    /// <summary>The kept chain's owner, in the engine's
    /// <see cref="Activation.WasmChainCache"/>. A pinned handle is a root of
    /// its own, freed by nobody but its Free: when the engine is gone, this
    /// finalizer is what frees the kept chain's, or the arrays they pin
    /// would stay pinned and alive for good.</summary>
    private sealed class ChainKeeper(BrowserWasmWorld world)
    {
        public BrowserWasmWorld World { get; } = world;
        public Chain? Chain { get; set; }

        public void Release()
        {
            Chain?.ReleasePins();
            GC.SuppressFinalize(this);
        }

        ~ChainKeeper() => Chain?.ReleasePins();
    }

    /// <summary>The rows' address, repinning if the table grew.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long RowsAddress()
    {
        long[] rows = _table.Rows;
        return ReferenceEquals(_pinnedRows, rows) ? _rowsPinAddr
            : Chain.Repin(ref _rowsPin, ref _pinnedRows, rows, ref _rowsPinAddr);
    }

    /// <summary>This thread's module index, brought up to date with every
    /// installed module (registering the ones this thread has not seen).</summary>
    private long ModuleIndexAddress(ThreadIndex t)
    {
        int count = _registrations.Count;
        if (t.Covered == count) return t.Address;
        int[] a = t.Map;
        if (a.Length < count)
        {
            int grown = a.Length;
            while (grown < count) grown *= 2;
            var next = GC.AllocateArray<int>(grown, pinned: true);
            Array.Fill(next, -1);
            Array.Copy(a, next, a.Length);
            t.Map = a = next;
            t.Address = (long)(nint)Marshal.UnsafeAddrOfPinnedArrayElement(a, 0);
        }
        int covered = count;
        for (int i = t.Covered; i < count; i++)
        {
            if (a[i] < 0) a[i] = _registrations[i].Index.Value;
            // One that did not register is asked again next time.
            if (a[i] < 0 && covered == count) covered = i;
        }
        t.Covered = covered;
        return t.Address;
    }

    private sealed class Chain : IWasmChainContext
    {
        private readonly BrowserWasmWorld _w;
        private readonly Activation _engine;
        private readonly long[] _mailbox = GC.AllocateArray<long>(WasmAbi.SlotCount, pinned: true);
        private readonly int _mailboxAt;
        private GCHandle _heapPin, _stackPin, _regsPin, _trailPin, _attrPin;
        // Each pin's address is taken when it is pinned: AddrOfPinnedObject is
        // a runtime call, too dear for a staging, which every crossing pays.
        // An address is good only while its pin is held, hence _open.
        private long _heapPinAddr, _stackPinAddr, _regsPinAddr;
        private readonly bool _kept;
        private bool _open, _released;
        private long _trailPinAddr;
        private long _attrPinAddr;
        private long[]? _attrRows;
        private GCHandle _callPin;
        private long _callPinAddr;
        private int[]? _callMarkers;
        private GCHandle _metaPin;
        private long _metaPinAddr;
        private long[]? _metaCache;
        private GCHandle _atomPin;
        private long _atomPinAddr;
        private int[]? _atomMarkers;
        private Cell[]? _heap, _stack, _regs;
        private int[]? _trail;
        private bool _engineAuthoritative;
        // The module index of the thread the chain was opened on: an engine
        // is thread-agile, so a kept chain takes it again at every opening.
        private ThreadIndex _index = null!;

        public Chain(BrowserWasmWorld w, Activation engine, bool kept)
        {
            _w = w;
            _engine = engine;
            _kept = kept;
            _globalImageAddress = (long)(nint)Marshal.UnsafeAddrOfPinnedArrayElement(_globalImage, 0);
            _mailboxAt = (int)(nint)Marshal.UnsafeAddrOfPinnedArrayElement(_mailbox, 0);
            Open();
        }

        public bool IsOpen => _open;

        /// <summary>Opens a kept chain for another entry, or false when it
        /// is open already (this entry is nested in it).</summary>
        public bool TryReopen()
        {
            if (_open || _released) return false;
            // As a new chain's: no slot the last entry left is read as this one's.
            Array.Clear(_mailbox);
            Open();
            return true;
        }

        private void Open()
        {
            _index = _w._moduleIndex.Value!;
            if (_index.Facts < 0) _index.Facts = FactsIndex.Value;
            _open = true;
            try { Stage(); }
            catch { _open = false; throw; }
        }

        /// <summary>Pins the engine areas and fills the mailbox with their
        /// real addresses plus the scalars. The arrays are only replaced
        /// (growth, GC) by managed code, and managed code only runs with the
        /// chain synced back to the engine, so the pins are stable for the
        /// life of the staging -- D2. The table rows and the module index
        /// are re-read here too: an install during a nested builtin becomes
        /// visible at the restaging that follows it.</summary>
        private void Stage()
        {
            if (!_open)
                throw new InvalidOperationException("staging a chain that is not open");
            // Diagnostic builds only, like every clock read on this path: in
            // a browser one read costs microseconds (the probe's `clock` line
            // measures it), and a chain crosses here and Call on every entry.
#if SHUMWAY_DIAG
            long t0 = Stopwatch.GetTimestamp();
#endif
            _engine.EnsureWasmRegisters(_w._modules.RegisterDemand);
            _engine.AttrMirrorEnable();
            _engine.MetaResolutionObserver = _w.MetaObserver;
            var heap = _engine.WasmHeapView;
            var stack = _engine.WasmStackView;
            var regs = _engine.WasmRegistersView;
            var trail = _engine.WasmBindingTrailView;
            _engine.ReserveWasmExtraTrail();
            if (!ReferenceEquals(_heap, heap)) Repin(ref _heapPin, ref _heap, heap, ref _heapPinAddr);
            if (!ReferenceEquals(_stack, stack)) Repin(ref _stackPin, ref _stack, stack, ref _stackPinAddr);
            if (!ReferenceEquals(_regs, regs)) Repin(ref _regsPin, ref _regs, regs, ref _regsPinAddr);
            if (!ReferenceEquals(_trail, trail)) Repin(ref _trailPin, ref _trail, trail, ref _trailPinAddr);
            var bases = new Activation.WasmMailboxBases(
                _heapPinAddr,
                _stackPinAddr,
                _regsPinAddr,
                _trailPinAddr,
                HeapLimitCells: heap.Length - 8,
                StackLimitCells: stack.Length - 8,
                TrailLimitEntries: trail.Length - 8,
                FunctorTableBase: BrowserWasmTier.FunctorMirrorAddress(),
                ResumeTableBase: _w.RowsAddress(),
                ResumeTableRows: _w._table.Length,
                ModuleIndexBase: _w.ModuleIndexAddress(_index),
                TraceBase: TraceRingAddress(),
                TraceLimit: _traceRing?.Length ?? 0,
                AttrTableBase: AttrMirrorAddress(),
                AttrTableMask: _engine.AttrMirrorMask,
                FdDomFunctorBase: FdDomFunctorAddress(),
                FdDomFunctorLength: FdDomFunctorTable.Cells.Length,
                CallMarkerBase: CallMarkerAddress(),
                CallMarkerLength: _w._table.CallMarkers.Length,
                MetaCacheBase: MetaCacheAddress(),
                MetaCacheMask: _w._table.MetaCacheMask,
                AtomMarkerBase: AtomMarkerAddress(),
                AtomMarkerLength: _w._table.AtomCallMarkers.Length,
                AttrLogBase: AttrLogAddress(),
                AttrLogLength: _engine.AttrLogCount,
                ExtraTrailBase: ExtraTrailAddress(),
                AttrOrphanBase: OrphanRingAddress(),
                AttrOrphanLimit: _engine.WasmOrphanRingView.Length,
                ArithTableBase: ArithTableAddress(out int arithLength),
                ArithTableLength: arithLength,
                AttrWriteBase: AttrWriteRingAddress(),
                AttrWriteLimit: _engine.WasmAttrWriteRingView.Length
                                / WasmAbi.AttrWriteEntryInts,
                ExtraTrailLimitEntries: _engine.WasmExtraTrailView.Length - 8,
                AttrMirrorBudget: _engine.AttrMirrorInsertBudget,
                AttrDropBase: AttrDropRingAddress(),
                AttrDropLimit: _engine.WasmAttrDropRingView.Length,
                WakeRingBase: WakeRingAddress(),
                WakeRingLimit: _engine.WasmWakeRingView.Length / WasmAbi.WakeEntryInts,
                AttrModuleBase: AttrModuleAddress(),
                AttrModuleCount: _engine.WasmAttrModuleCount,
                FindallRingBase: FindallRingAddress(),
                FindallRingLimit: WasmAbi.FindallRingEntries,
                GlobalWriteBase: GlobalWriteRingAddress(),
                GlobalWriteLimit: _engine.WasmGlobalWriteRingView.Length / WasmAbi.GlobalWriteEntryLongs,
                FunctorReverseBase: FunctorReverseAddress(out int funRevMask),
                FunctorReverseMask: funRevMask,
                GlobalVarBase: GlobalVarImageAddress(out int globalPairs),
                GlobalVarCount: globalPairs,
                AttrImageShared: true,
                FactDirBase: FactDirectoryAddress(out int factMask),
                FactDirMask: factMask,
                FactsModule: _index.Facts);
            if (!_engine.TryFillWasmMailbox(_mailbox, bases))
                throw new InvalidOperationException(
                    "a mode-incompatible activation reached the wasm world");
            _engineAuthoritative = false;
#if SHUMWAY_DIAG
            DiagStageTicks += Stopwatch.GetTimestamp() - t0;
#endif
        }

        /// <summary>The '$fd_dom' functor table's address (ADR-051). Pinned
        /// once: the contents are interned at startup and never change, so
        /// unlike every other area here there is nothing to repin.</summary>
        private static GCHandle _fdDomPin;
        private static long _fdDomPinAddr;

        /// <summary>Trace MODE's ring, pinned for the module to write into.
        /// Allocated only once something arms the trace, so an ordinary run
        /// carries neither the buffer nor the pin.</summary>
        private static long[]? _traceRing;
        private static GCHandle _tracePin;
        private static long _tracePinAddr;

        private static long TraceRingAddress()
        {
            if (!Shumway.Core.Diagnostics.CommitTrace.Enabled) return 0;
            if (_traceRing is null)
            {
                _traceRing = new long[64 * 1024];
                _tracePin = GCHandle.Alloc(_traceRing, GCHandleType.Pinned);
                _tracePinAddr = (long)_tracePin.AddrOfPinnedObject();
            }
            return _tracePinAddr;
        }

        /// <summary>Moves whatever the module wrote into the host's trace and
        /// empties the ring. Called wherever the chain comes out, so the two
        /// tiers' events land in one stream in the order they happened.
        /// </summary>
        private void DrainTraceRing()
        {
            if (_traceRing is null) return;
            int n = (int)ReadSlot(WasmAbi.TraceTop);
            for (int i = 0; i < n && i < _traceRing.Length; i++)
            {
                long rec = _traceRing[i];
                int kind = (int)(rec & 0xFF);
                int payload = (int)(rec >> 8);
                Shumway.Core.Diagnostics.CommitTrace.Note(
                    _engine.CellsAllocated,
                    kind == 1 ? Shumway.Core.Diagnostics.CommitTrace.Kind.Push
                              : Shumway.Core.Diagnostics.CommitTrace.Kind.Cut,
                    -1, payload);
            }
            WriteSlot(WasmAbi.TraceTop, 0);
        }

        private static long FdDomFunctorAddress()
        {
            if (!_fdDomPin.IsAllocated)
            {
                _fdDomPin = GCHandle.Alloc(FdDomFunctorTable.Cells,
                                           GCHandleType.Pinned);
                _fdDomPinAddr = (long)_fdDomPin.AddrOfPinnedObject();
            }
            return _fdDomPinAddr;
        }

        /// <summary>The atom marker table's address, repinning when the host
        /// grew it -- same rule as the call markers.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long AtomMarkerAddress()
        {
            int[] markers = _w._table.AtomCallMarkers;
            return ReferenceEquals(_atomMarkers, markers) ? _atomPinAddr
                : Repin(ref _atomPin, ref _atomMarkers, markers, ref _atomPinAddr);
        }

        /// <summary>The meta cache's address. It is never replaced once
        /// allocated, so this pins once.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long MetaCacheAddress()
        {
            long[] rows = _w._table.MetaCache;
            return ReferenceEquals(_metaCache, rows) ? _metaPinAddr
                : Repin(ref _metaPin, ref _metaCache, rows, ref _metaPinAddr);
        }

        /// <summary>The call-marker table's address, repinning when the host
        /// grew it. Same rule as the rows: the array is replaced on growth, so
        /// the address cannot be cached across a staging.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long CallMarkerAddress()
        {
            int[] markers = _w._table.CallMarkers;
            return ReferenceEquals(_callMarkers, markers) ? _callPinAddr
                : Repin(ref _callPin, ref _callMarkers, markers, ref _callPinAddr);
        }

        /// <summary>The attribute trail log's home column, pinned the same
        /// way and for the same reason: the array is replaced on growth, so
        /// caching the address across a staging would hand the module a
        /// freed one. Enabling it here is what makes an engine that never
        /// meets a wasm world pay nothing for attribute mutation.</summary>
        private GCHandle _attrLogPin;
        private long _attrLogPinAddr;
        private int[]? _attrLogHomesPinned;

        /// <summary>The extra trail, pinned. The one area the module
        /// rewrites rather than only appending to -- a cut compacts it in
        /// place -- which in this world costs nothing extra, because pinning
        /// means the engine's array is the image and there is no copy back
        /// to get wrong.</summary>
        private GCHandle _extraTrailPin;
        private long _extraTrailPinAddr;
        private ExtraTrailEntry[]? _extraTrailPinned;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long ExtraTrailAddress()
        {
            ExtraTrailEntry[] t = _engine.WasmExtraTrailView;
            if (t.Length == 0) return 0;
            return ReferenceEquals(_extraTrailPinned, t) ? _extraTrailPinAddr
                : Repin(ref _extraTrailPin, ref _extraTrailPinned, t, ref _extraTrailPinAddr);
        }

        /// <summary>The orphaned-record ring, pinned. The module writes,
        /// the host drains on the way out.</summary>
        private GCHandle _orphanPin;
        private long _orphanPinAddr;
        private int[]? _orphanPinned;

        /// <summary>The global-variable image: (atom id, cell) pairs of the
        /// keys a module may read itself, pinned. Rewritten only when the
        /// store's version or the activation moved, which is what keeps a
        /// staging that follows a b_setval cheap for every staging that does
        /// not.</summary>
        private readonly long[] _globalImage = GC.AllocateArray<long>(2 * 32, pinned: true);
        private long _globalImageAddress;
        private int _globalImageVersion = -1, _globalImageOwner = -1, _globalImagePairs;
        // The store too: a version is a count per store, and a kept chain
        // outlives entries.
        private object? _globalImageStore;

        private long GlobalVarImageAddress(out int pairs)
        {
            if (_engine.Host is not Shumway.Builtins.IGlobalVarHost host)
            { pairs = 0; _engine.WasmGlobalStore = null; return 0; }
            var store = host.GlobalVars;
            _engine.WasmGlobalStore = store;
            if (store.Version != _globalImageVersion || _engine.InstanceId != _globalImageOwner
                || !ReferenceEquals(store, _globalImageStore))
            {
                _globalImagePairs = store.WriteLiveCells(_globalImage, _engine.InstanceId);
                _globalImageVersion = store.Version;
                _globalImageOwner = _engine.InstanceId;
                _globalImageStore = store;
            }
            pairs = _globalImagePairs;
            return _globalImageAddress;
        }

        /// <summary>The arithmetic functor table, pinned. It is replaced
        /// when it grows with the functor table, so the address is re-taken
        /// rather than cached across a staging. The table is the process's
        /// and the pin is this chain's: a pin shared by every engine would be
        /// freed by one while another's module still reads through it.</summary>
        private GCHandle _arithPin;
        private long _arithPinAddr;
        private int[]? _arithPinned;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long ArithTableAddress(out int length)
        {
            int[] r = Shumway.Builtins.ArithFunctorTable.Current(_engine.ArityArithmetic, out length);
            if (r.Length == 0) return 0;
            return ReferenceEquals(_arithPinned, r) ? _arithPinAddr
                : Repin(ref _arithPin, ref _arithPinned, r, ref _arithPinAddr);
        }

        /// <summary>The parked attribute writes, pinned.</summary>
        private GCHandle _attrWritePin;
        private long _attrWritePinAddr;
        private int[]? _attrWritePinned;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long AttrWriteRingAddress()
        {
            int[] r = _engine.WasmAttrWriteRingView;
            return ReferenceEquals(_attrWritePinned, r) ? _attrWritePinAddr
                : Repin(ref _attrWritePin, ref _attrWritePinned, r, ref _attrWritePinAddr);
        }

        /// <summary>The dropped-record ring, pinned.</summary>
        private GCHandle _attrDropPin;
        private long _attrDropPinAddr;
        private int[]? _attrDropPinned;

        /// <summary>The parked wakeups and the attribute module list, pinned
        /// for the chain like the rings above.</summary>
        private GCHandle _wakePin, _attrModulePin;
        private long _wakePinAddr;
        private long _attrModulePinAddr;
        private int[]? _wakePinned, _attrModulePinned;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long WakeRingAddress()
        {
            int[] r = _engine.WasmWakeRingView;
            return ReferenceEquals(_wakePinned, r) ? _wakePinAddr
                : Repin(ref _wakePin, ref _wakePinned, r, ref _wakePinAddr);
        }

        private GCHandle _findallPin;
        private long _findallPinAddr;
        private long[]? _findallPinned;
        private GCHandle _globalWritePin;
        private long _globalWritePinAddr;
        private long[]? _globalWritePinned;

        // The fact tables' directory, the tables pinned where they are. The
        // pins are the image's, not this chain's: they stay for the next entry.
        private long FactDirectoryAddress(out int mask)
        {
            if (_engine.WasmFactTables is not { } facts) { mask = 0; return 0; }
            facts.PinImage(out long directory, out mask);
            return directory;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long GlobalWriteRingAddress()
        {
            long[] r = _engine.WasmGlobalWriteRingView;
            return ReferenceEquals(_globalWritePinned, r) ? _globalWritePinAddr
                : Repin(ref _globalWritePin, ref _globalWritePinned, r, ref _globalWritePinAddr);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long FindallRingAddress()
        {
            long[] r = _engine.WasmFindallRingView;
            return ReferenceEquals(_findallPinned, r) ? _findallPinAddr
                : Repin(ref _findallPin, ref _findallPinned, r, ref _findallPinAddr);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long AttrModuleAddress()
        {
            int[] r = _engine.WasmAttrModuleView;
            return ReferenceEquals(_attrModulePinned, r) ? _attrModulePinAddr
                : Repin(ref _attrModulePin, ref _attrModulePinned, r, ref _attrModulePinAddr);
        }

        /// <summary>The reverse functor table, pinned. Replaced when it
        /// grows, so the address is re-taken rather than cached. This
        /// chain's pin, as the arithmetic table's.</summary>
        private GCHandle _funRevPin;
        private long _funRevPinAddr;
        private long[]? _funRevPinned;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long FunctorReverseAddress(out int mask)
        {
            long[] r = Shumway.Core.FunctorReverseTable.Current(out mask);
            return ReferenceEquals(_funRevPinned, r) ? _funRevPinAddr
                : Repin(ref _funRevPin, ref _funRevPinned, r, ref _funRevPinAddr);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long AttrDropRingAddress()
        {
            int[] r = _engine.WasmAttrDropRingView;
            return ReferenceEquals(_attrDropPinned, r) ? _attrDropPinAddr
                : Repin(ref _attrDropPin, ref _attrDropPinned, r, ref _attrDropPinAddr);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long OrphanRingAddress()
        {
            int[] r = _engine.WasmOrphanRingView;
            return ReferenceEquals(_orphanPinned, r) ? _orphanPinAddr
                : Repin(ref _orphanPin, ref _orphanPinned, r, ref _orphanPinAddr);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long AttrLogAddress()
        {
            _engine.AttrLogMirrorEnable();
            if (_engine.AttrLogCount == 0) return 0;
            int[] homes = _engine.AttrLogHomes;
            return ReferenceEquals(_attrLogHomesPinned, homes) ? _attrLogPinAddr
                : Repin(ref _attrLogPin, ref _attrLogHomesPinned, homes, ref _attrLogPinAddr);
        }

        /// <summary>The attribute image's address, repinning when the host
        /// replaced the array. It is replaced on every growth and on every
        /// rebuild, so caching the address across a staging would hand the
        /// module a freed one.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long AttrMirrorAddress()
        {
            long[] rows = _engine.AttrMirrorRows;
            if (rows.Length == 0) return 0;
            return ReferenceEquals(_attrRows, rows) ? _attrPinAddr
                : Repin(ref _attrPin, ref _attrRows, rows, ref _attrPinAddr);
        }

        /// <summary>The out-of-line half of every area's address: the array
        /// was replaced, so its old pin goes and the new one is taken. Kept
        /// apart so the check that nothing moved, which is all a staging
        /// usually does, inlines into it.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static long Repin<T>(ref GCHandle pin, ref T? pinned, T current, ref long address)
            where T : class
        {
            if (pin.IsAllocated) pin.Free();
            pin = GCHandle.Alloc(current, GCHandleType.Pinned);
            address = (long)pin.AddrOfPinnedObject();
            pinned = current;
            return address;
        }

        public WasmVerdict Call(WasmTarget target)
        {
#if SHUMWAY_DIAG
            long t0 = Stopwatch.GetTimestamp();
#endif
            int id = target.ModuleId;
            int index = (uint)id < (uint)_index.Covered ? _index.Map[id] : -1;
            if (index < 0) index = _w._registrations[id].Index.Value;
            int v = WebShumwayApp.WasmCall(index, _mailboxAt, target.Cursor);
#if SHUMWAY_DIAG
            DiagCallTicks += Stopwatch.GetTimestamp() - t0;
#endif
            return (WasmVerdict)v;
        }

        public bool TryResolve(int functorId, int address, out WasmTarget target)
            => _w._modules.TryResolve(functorId, address, out target);

        private WasmModuleRegistry.Module Current
            => _w._modules.ById((int)_mailbox[WasmAbi.CurrentModuleId]);

        public long TranslatePcToLive(long buildPc)
            => Current.AddrIndex.Translate(buildPc, _w._liveByFid);

        public int OwnerFunctorOf(long buildPc) => Current.AddrIndex.OwnerFunctorOf(buildPc);

        public long ReadSlot(int slot) => _mailbox[slot];

        public void WriteSlot(int slot, long value) => _mailbox[slot] = value;

        // Here an address is a runtime address: the module's memory and the
        // host's are the same one, which is the whole reason this world pins
        // instead of copying.
        public long ReadWord(long address) => Marshal.ReadInt64((nint)address);

        public void SyncEngine()
        {
            if (_engineAuthoritative) return;
            // Whatever the module traced belongs in the stream before the
            // host resumes writing to it, or the two tiers interleave wrong.
            DrainTraceRing();
            _engine.SyncFromWasmMailbox(_mailbox);
            _engineAuthoritative = true;
        }

        public void RefreshFromEngine()
        {
            if (!_engineAuthoritative)
                throw new InvalidOperationException("refresh without a preceding sync");
            Stage();
        }

        /// <summary>Ends the entry. A kept chain keeps its pins for the next
        /// one; any other frees them here.</summary>
        public void Dispose()
        {
            try { SyncEngine(); }
            finally
            {
                _open = false;
                if (!_kept) ReleasePins();
            }
        }

        /// <summary>Every pin this chain took, not only the areas': a handle
        /// left allocated is never freed, and the collector scans every
        /// pinned handle on every pass. Final: a released chain does not
        /// open again, so no address it cached outlives its pin.</summary>
        public void ReleasePins()
        {
            _released = true;
            Unpin(ref _heapPin); Unpin(ref _stackPin);
            Unpin(ref _regsPin); Unpin(ref _trailPin);
            Unpin(ref _attrPin); Unpin(ref _callPin);
            Unpin(ref _metaPin); Unpin(ref _atomPin);
            Unpin(ref _attrLogPin); Unpin(ref _extraTrailPin);
            Unpin(ref _orphanPin); Unpin(ref _attrWritePin);
            Unpin(ref _attrDropPin); Unpin(ref _wakePin);
            Unpin(ref _attrModulePin); Unpin(ref _findallPin);
            Unpin(ref _globalWritePin);
            Unpin(ref _arithPin); Unpin(ref _funRevPin);
        }

        private static void Unpin(ref GCHandle pin)
        {
            if (pin.IsAllocated) pin.Free();
        }
    }
}

/// <summary>Boot-time wiring of the wasm tier: the promotion store's
/// <c>Promoter</c> compiles each promoted predicate as a module of its own
/// (the batch path, all candidates as one), installs it into the engine's
/// world, and wraps the chain-driving verdict loop. Gated by
/// <see cref="RuntimeCaps.SupportsWasmCodegen"/> -- only Shumway.Web turns
/// the feature switch on.</summary>
internal static class BrowserWasmTier
{
    // The functor-arity mirror the general unifier reads, pinned and
    // process-wide: append-only under the lock, read lock-free by the wasm.
    private static long[] _functorMirror = GC.AllocateArray<long>(4096, pinned: true);
    private static int _functorSynced;
    private static readonly object _functorMirrorLock = new();


    /// <summary>The deopt sites that actually cost, heaviest first, each
    /// named by the instruction it steps aside at. A deopt pays a full image
    /// staging, so a handful of hot sites can dominate a run: this is the
    /// list that says which one to open-code next, instead of guessing from
    /// the total.</summary>
    /// <summary>The functors that asked for the last group build, named.</summary>
    internal static string TriggerNames(WasmPromotionStore w)
    {
        var names = new List<string>();
        foreach (int f in w.LastBatchTrigger)
        {
            var (aid, ar) = FunctorTable.Lookup(f);
            names.Add($"{AtomTable.GetById(aid)?.Name}/{ar}");
            if (names.Count == 6) break;
        }
        return string.Join(" ", names)
            + (w.LastBatchTrigger.Count > 6
                ? $" and {w.LastBatchTrigger.Count - 6} more" : "");
    }

    /// <summary>The builtin exits, ranked. Same shape as the deopt ranking
    /// and for the same reason: a total says a storm happened, a ranking
    /// says which one.</summary>
    internal static string BuiltinRankingReport()
    {
        if (!WasmTierDelegate.DiagCompiledIn) return "";
        var rank = WasmTierDelegate.BuiltinRanking();
        if (rank.Count == 0) return "";
        long total = WasmTierDelegate.DiagBuiltins;
        var sb = new System.Text.StringBuilder();
        sb.Append("%   builtin exits (of ").Append(total).Append(", ")
          .Append(rank.Count).Append(" distinct):\n");
        for (int i = 0; i < rank.Count && i < 24; i++)
        {
            var (name, arity, hits) = rank[i];
            double pct = total > 0 ? hits * 100.0 / total : 0;
            sb.Append($"%     {hits} ({pct:F0}%) {name}/{arity}\n");
        }
        return sb.ToString();
    }

    /// <summary>Which buffer last ran out, if one did. The ISO term says
    /// only "memory", which is right for a program and useless for finding
    /// out why one engine ran out where another did not.</summary>
    /// <summary>Who asks for the builtins, heaviest pair first. The plain
    /// tally says which builtin a run leaves for; when one of them is the
    /// whole run, the next question is always who is asking, and the answer
    /// names a clause to read.</summary>
    internal static string BuiltinCallerReport()
    {
        var rank = WasmTierDelegate.BuiltinCallerRanking();
        if (rank.Count == 0) return "";
        var sb = new System.Text.StringBuilder();
        sb.Append("%   builtin callers (").Append(rank.Count)
          .Append(" pairs):").Append(System.Environment.NewLine);
        for (int i = 0; i < rank.Count && i < 10; i++)
        {
            var (bid, fid, hits) = rank[i];
            string bn;
            try
            {
                var e2 = Shumway.Builtins.BuiltinsRegistry.GetById(bid);
                bn = e2.Name + "/" + e2.Arity;
            }
            catch (System.Exception) { bn = "?id" + bid; }
            string cn;
            try
            {
                var (aid, ar) = Shumway.Core.FunctorTable.Lookup(fid);
                cn = (Shumway.Core.AtomTable.GetById(aid)?.Name ?? "?") + "/" + ar;
            }
            catch (System.Exception) { cn = "fid" + fid; }
            sb.Append("%     ").Append(hits).Append(' ').Append(bn)
              .Append(" from ").Append(cn).Append(System.Environment.NewLine);
        }
        return sb.ToString();
    }

    internal static string AreaReport()
        => "%   high water: stackTop=" + WasmTierDelegate.DiagMaxStackTop
         + " choiceTop=" + WasmTierDelegate.DiagMaxChoiceTop
         + System.Environment.NewLine
         + (WasmTierDelegate.DiagCpCensus is { } c
             ? "%   cp chain: " + c + System.Environment.NewLine : "")
         + (WasmTierDelegate.DiagEnvCensus is { } e
             ? "%   env chain: " + e + System.Environment.NewLine : "");

    /// <summary>Where the delegate's time went. The pieces sum:
    /// delegate = inside wasm + staging + builtins + the glue of the
    /// verdict loop, and a run that is slower than Tier 0 has to say
    /// which of those it is before anything is tuned.</summary>
    internal static string TimingReport()
    {
        double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        double del = WasmTierDelegate.DiagDelegateTicks * f;
        double inw = BrowserWasmWorld.DiagCallTicks * f;
        double stg = BrowserWasmWorld.DiagStageTicks * f;
        double bti = WasmTierDelegate.DiagBuiltinTicks * f;
        // The interpreter's run brackets the delegate (it dispatches into
        // it), so what it spent on its own is the difference: the bytecode a
        // deopt hands it, and every predicate the tier does not cover.
        double run = Shumway.Interpreter.BytecodeInterpreter.DiagRunTicks * f;
        // The staging's own diagnostic checks, which walk the whole attribute
        // table: a cost of this build, not of the tier, so it is shown apart.
        double ver = Activation.DiagStagingVerifyTicks * f;
        return $"%   delegate {del:F1} ms = inWasm {inw:F1} + stage {stg - ver:F1}"
             + $" + builtins {bti:F1} + glue {del - inw - stg - bti:F1}"
             + $" + verify {ver:F1}; interp {run - del:F1} ms"
             + System.Environment.NewLine;
    }

    internal static string CompactReport()
        => "%   cut compactions: " + Shumway.Core.Diagnostics.CompactCensus.Walks
         + " walks, " + Shumway.Core.Diagnostics.CompactCensus.Dropped
         + " dropped something; "
         + Shumway.Core.Diagnostics.CompactCensus.ReadTheLog + " read the log, "
         + Shumway.Core.Diagnostics.CompactCensus.WroteTheLog + " wrote it, "
         + Shumway.Core.Diagnostics.CompactCensus.DroppedARecord + " dropped a record, "
         + Shumway.Core.Diagnostics.CompactCensus.ClippedAFrame + " clipped a frame; "
         + Shumway.Core.Diagnostics.CompactCensus.ReachableByAnImage
         + " need only a READ image; "
         + Shumway.Core.Diagnostics.CompactCensus.OrphansCleared
         + " records parked by the module and cleared here; put_atts "
         + Shumway.Core.Diagnostics.CompactCensus.AttrPutUpdate + " update / "
         + Shumway.Core.Diagnostics.CompactCensus.AttrPutInsert + " insert"
         + "; del_atts no-list " + Shumway.Core.Diagnostics.CompactCensus.AttrDelShape[0]
         + " / no-match " + Shumway.Core.Diagnostics.CompactCensus.AttrDelShape[1]
         + " / emptied " + Shumway.Core.Diagnostics.CompactCensus.AttrDelShape[2]
         + " / update " + Shumway.Core.Diagnostics.CompactCensus.AttrDelShape[3]
         + "; declined inserts on-attvar "
         + Shumway.Core.Diagnostics.CompactCensus.InsertOnAttVar
         + " / on-plain " + Shumway.Core.Diagnostics.CompactCensus.InsertOnPlain
         + " / with-orphan " + Shumway.Core.Diagnostics.CompactCensus.InsertWithOrphan
         + "; univ compose " + Shumway.Core.Diagnostics.CompactCensus.UnivCompose
         + " declined " + UnivDeclinedReport()
         + System.Environment.NewLine;

    private static string UnivDeclinedReport()
    {
        var sb = new System.Text.StringBuilder();
        var t = Shumway.Core.Diagnostics.CompactCensus.UnivDeclinedTag;
        for (int i = 0; i < t.Length; i++)
            if (t[i] > 0) sb.Append((Shumway.Core.Tag)i).Append('=').Append(t[i]).Append(' ');
        return sb.Length == 0 ? "none" : sb.ToString().TrimEnd();
    }

    internal static string ExhaustionReport()
        => Shumway.Core.Activation.LastExhausted is { } b
            ? "%   last resource_error(memory): " + b + "\n" : "";

    /// <summary>The callees a chain could not continue into, heaviest
    /// first. A foreign exit means the callee has no module at all, so
    /// the chain closes and the interpreter runs it -- the count says how
    /// much there is to remove, and this says what.</summary>
    internal static string ForeignRankingReport(PrologEngine engine)
    {
        var rank = WasmTierDelegate.ForeignRanking();
        if (rank.Count == 0) return "";
        // Does the callee exist as a static predicate, and at what
        // address? A functor that names one which was simply not
        // promoted is a promotion question; one that names none, or one
        // sharing an address with a mangled sibling, is a naming bug.
        var addrOf = new Dictionary<int, int>();
        foreach (var (a2, p) in WasmPromotionStore.StaticPredicatesOf(engine))
            addrOf[p.FunctorId] = a2;
        var sb = new System.Text.StringBuilder();
        long total = WasmTierDelegate.DiagForeignExits;
        sb.Append("%   foreign callees (of ").Append(total).Append(", ")
          .Append(rank.Count).Append(" distinct):\n");
        for (int i = 0; i < rank.Count && i < 16; i++)
        {
            var (fid, hits) = rank[i];
            var (aid, ar) = Shumway.Core.FunctorTable.Lookup(fid);
            double pct = total > 0 ? hits * 100.0 / total : 0;
            string name = Shumway.Core.AtomTable.GetById(aid)?.Name ?? "?";
            string where = addrOf.TryGetValue(fid, out int at)
                ? $" static@{at}" : " NOT a static predicate";
            // The same name under some module, and where that sits.
            string twin = "";
            foreach (var kv in addrOf)
            {
                var (taid, tar) = Shumway.Core.FunctorTable.Lookup(kv.Key);
                string tn = Shumway.Core.AtomTable.GetById(taid)?.Name ?? "";
                if (tar != ar || kv.Key == fid) continue;
                if (tn == name || tn.EndsWith("$" + name, System.StringComparison.Ordinal))
                    twin += $" | {tn}/{tar}@{kv.Value}";
            }
            sb.Append($"%     {hits} ({pct:F0}%) {name}/{ar}{where}{twin}\n");
        }
        return sb.ToString();
    }

    internal static string DeoptRankingReport(PrologEngine engine)
    {
        var rank = WasmTierDelegate.DeoptRanking();
        if (rank.Count == 0) return "";
        var spans = new List<(int Lo, int Hi, Shumway.Compiler.Wam.CompiledPredicate Pred)>();
        foreach (var (addr, pred) in WasmPromotionStore.StaticPredicatesOf(engine))
            spans.Add((addr, addr + pred.Bytecode.Length, pred));

        var sb = new System.Text.StringBuilder();
        long total = WasmTierDelegate.DiagDeopts;
        // The distinct count leads: a flat spread over hundreds of sites and a
        // storm at three are different problems, and only this number tells
        // them apart. A truncated list looks the same either way.
        sb.Append("%   deopt sites (of ").Append(total).Append(", ")
          .Append(rank.Count).Append(" distinct):\n");
        for (int i = 0; i < rank.Count && i < 24; i++)
        {
            var (pc, hits) = rank[i];
            string where = $"0x{pc:X}";
            foreach (var sp in spans)
                if (pc >= sp.Lo && pc < sp.Hi)
                {
                    var (aid, ar) = Shumway.Core.FunctorTable.Lookup(sp.Pred.FunctorId);
                    var op = (Shumway.Core.Opcode)sp.Pred.Bytecode[pc - sp.Lo];
                    where = $"{Shumway.Core.AtomTable.GetById(aid)?.Name}/{ar}"
                          + $"@+{pc - sp.Lo} {op}";
                    break;
                }
            double pct = total > 0 ? hits * 100.0 / total : 0;
            sb.Append($"%     {hits} ({pct:F0}%) {where}\n");
        }
        if (WasmTierDelegate.DiagDeoptOverflow > 0)
            sb.Append($"%     {WasmTierDelegate.DiagDeoptOverflow} at sites past the table\n");

        // Why a meta-call declined, not just where. A site named
        // "$wake_call/1@+28 CallBuiltin" says a meta-call went to the host
        // and nothing more: the goal could be a builtin no marker can name,
        // a pair the host never published, or a shape this path does not
        // handle, and those want three different fixes.
        var hist = WasmTierDelegate.DiagMetaGuardHist;
        long guards = 0;
        for (int g = 0; g < hist.Length; g++) guards += hist[g];
        if (guards > 0)
        {
            sb.Append("%   deopt reasons (of ").Append(guards).Append("):\n");
            for (int g = 0; g < hist.Length; g++)
            {
                if (hist[g] == 0) continue;
                sb.Append($"%     {hist[g]} guard {g}: ")
                  .Append(Shumway.Compiler.Wasm.WasmPredicateCompiler.DeoptReasonName(g));
                // The functor last seen at this code, where the site stamped
                // one: a row saying 400 meta-calls found no marker only
                // becomes actionable when it says 400 of what.
                long gfid = WasmTierDelegate.DiagGuardFids[g];
                // Guard 34 stamps a cell TAG there, not a functor: what
                // an arithmetic operand turned out to be is the whole
                // question, and reading it as a functor id would name
                // some unrelated predicate.
                if (g == 25)
                {
                    // The unifier stamps which of its six reasons.
                    string[] why = ["?", "trail full", "worklist full at entry",
                        "an attributed variable", "worklist full on a compound",
                        "worklist full on a list",
                        "a bignum, rational, packed string or foreign"];
                    sb.Append("  [")
                      .Append(gfid >= 0 && gfid < why.Length ? why[gfid] : gfid.ToString())
                      .Append(']');
                }
                else if (g == 34)
                {
                    var t34 = (Shumway.Core.Tag)(gfid >> 32);
                    sb.Append("  [last tag: ").Append(t34);
                    if (t34 == Shumway.Core.Tag.Str && (int)gfid != 0)
                    {
                        var (a34, r34) = Shumway.Core.FunctorTable.Lookup((int)gfid);
                        sb.Append(" = ").Append(Shumway.Core.AtomTable.GetById(a34)?.Name)
                          .Append('/').Append(r34);
                    }
                    sb.Append(']');
                }
                else if (g == 9 && gfid != 0)
                {
                    // The meta cache key the probe missed with (WasmResumeTable.MetaKey):
                    // module atom + 1 above bit 36, an atom-goal flag at bit 35,
                    // the appended count at 32, the goal's functor or atom id below.
                    int module = (int)(gfid >> 36) - 1;
                    bool atomGoal = ((gfid >> 35) & 1) != 0;
                    int appended = (int)((gfid >> 32) & 7);
                    int goalKey = (int)gfid;
                    sb.Append("  [last: ")
                      .Append(Shumway.Core.AtomTable.GetById(module)?.Name ?? "?").Append(':');
                    if (atomGoal)
                        sb.Append(Shumway.Core.AtomTable.GetById(goalKey)?.Name ?? "?").Append("/0");
                    else
                    {
                        var (g9aid, g9ar) = Shumway.Core.FunctorTable.Lookup(goalKey);
                        sb.Append(Shumway.Core.AtomTable.GetById(g9aid)?.Name ?? "?")
                          .Append('/').Append(g9ar);
                    }
                    if (appended > 0) sb.Append(" +").Append(appended);
                    sb.Append(']');
                }
                else if (gfid > 0)
                {
                    var (gaid, gar) = Shumway.Core.FunctorTable.Lookup((int)gfid);
                    sb.Append("  [last: ")
                      .Append(Shumway.Core.AtomTable.GetById(gaid)?.Name)
                      .Append('/').Append(gar).Append(']');
                }
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    internal static long FunctorMirrorAddress()
    {
        SyncFunctorMirror();
        return (long)(nint)Marshal.UnsafeAddrOfPinnedArrayElement(_functorMirror, 0);
    }

    /// <summary>Keeps the linear-memory image of the functor table current:
    /// an exact copy of the packed (atomId, arity) array, extended in place
    /// from where the last sync stopped.</summary>
    private static void SyncFunctorMirror()
    {
        int count = FunctorTable.IdLimit;
        if (count <= Volatile.Read(ref _functorSynced)) return;
        lock (_functorMirrorLock)
        {
            if (count > _functorMirror.Length)
            {
                int grown = _functorMirror.Length;
                while (grown < count) grown *= 2;
                var next = GC.AllocateArray<long>(grown, pinned: true);
                Array.Copy(_functorMirror, next, _functorMirror.Length);
                _functorMirror = next;
                // The new address is picked up at the next staging; the old
                // pinned array stays valid for any chain in flight.
            }
            int synced = _functorSynced;
            Volatile.Write(ref _functorSynced,
                FunctorTable.CopyPackedFrom(synced,
                    _functorMirror.AsSpan(synced, count - synced)));
        }
    }

    // The current engine's world; the stdlib bundle's module installs into it.
    private static BrowserWasmWorld? _world;

    internal static int ModuleCount() => _world?.ModuleCount ?? 0;


    internal static int ResumeRows() => _world?.ResumeRows ?? 0;
    internal static long ModuleBytes() => _world?.ModuleBytes ?? 0;

    /// <summary>jit_compile/1 for this page: the threshold alone does not
    /// describe the tier here, because the world is attached lazily and "all"
    /// means "compile the program now and at every consult", not "promote on
    /// the first call". Installed on the store so it survives query setup,
    /// and installed even when the tier is off -- otherwise nothing could
    /// turn it back on.</summary>
    internal static void WireJitControl(PrologEngine engine, WasmTierSettings settings)
    {
        engine.IlPromotion.JitPolicy = t => SetJit(engine, settings, t).Ok;
        engine.IlPromotion.JitFormPolicy = cps => SetForm(engine, settings, cps).Ok;
    }

    /// <summary>jit_compile(cps) and jit_compile(nocps): the form the next
    /// builds compile to, continuation functions at the budget grain
    /// (ADR-061, the wasm tier) or partitions. Under jit_compile(all) the
    /// next batch builds the program again in it; with a threshold, what
    /// already promoted goes back to its bytecode and promotes again in it.</summary>
    internal static (bool Ok, string Report) SetForm(PrologEngine engine,
        WasmTierSettings settings, bool cps)
    {
        if (!RuntimeCaps.SupportsWasmCodegen)
            return (!cps, "% jit_compile: the capability is off in this build\n");
        settings.Cps = cps;
        settings.Grain = WasmCpsGrain.Budget;
        if (engine.IlPromotion.Wasm is { Enabled: true } wa)
        {
            if (wa.CompileAllOnConsult) wa.ForceNextBatch();
            else engine.IlPromotion.QueueJitOff();
        }
        return (true, "% jit_compile: "
            + (cps ? "continuation functions (ADR-061)" : "partitions")
            + " from the next build on\n");
    }

    /// <summary>The policy proper. Returns the page's wording too, so
    /// jit_compile and jit_compile cannot drift apart: one of them is the
    /// other's spelling.</summary>
    internal static (bool Ok, string Report) SetJit(PrologEngine engine,
        WasmTierSettings settings, int threshold)
    {
        if (!RuntimeCaps.SupportsWasmCodegen)
            return (threshold == 0,
                "% jit_compile: the capability is off in this build\n");
        var store = engine.IlPromotion;
        if (threshold == 0)
        {
            settings.Disabled = true;
            settings.BootThreshold = 0;
            settings.BootBatch = false;
            if (store.Wasm is { } w) { w.Threshold = 0; w.CompileAllOnConsult = false; }
            // What is compiled leaves new calls now, and a choice point
            // inside it resumes in the bytecode: a notebook's session has
            // no later query setup to do it at.
            store.QueueJitOff();
            return (true, "% jit_compile: off. The goals after this one run on "
                + "Tier-0, and restart. gives an engine with no wasm at all\n");
        }
        settings.Disabled = false;      // asking for any of it un-disables
        // "all" is the batch, where the session can have one; a count is lazy.
        bool batch = threshold == 1 && settings.BatchAllowed;
        settings.BootThreshold = threshold;
        settings.BootBatch = batch;
        if (store.Wasm is null) Attach(engine, settings, threshold, batch);
        if (store.Wasm is not { } wa) return (false, "% jit_compile: could not attach\n");
        wa.Threshold = threshold;
        wa.CompileAllOnConsult = batch;
        if (!batch)
            return (true, $"% jit_compile: threshold={threshold} (lazy; "
                + "jit_compile(all) restores one build per program)\n");
        // The program did not change, the mode did: say so, or the tick
        // takes its early-out and "all" compiles nothing until something else
        // happens to trigger a batch.
        wa.ForceNextBatch();
        long b0 = Stopwatch.GetTimestamp();
        int batched = wa.CompileAllTick(engine);
        double ms = (Stopwatch.GetTimestamp() - b0) * 1000.0 / Stopwatch.Frequency;
        return (true, $"% jit_compile: all -- {batched} predicates compiled now "
            + $"({ms:F0} ms), threshold 1 from here; every consult "
            + "recompiles the new ones\n"
            + (wa.BundleFids.Count == 0 && batched > 100
                ? $"% (the stdlib bundle's wasm is not installed -- {BundleInstallNote})\n"
                : ""));
    }

    /// <summary>Attaches the tier. The default is the batch mode: one module
    /// for the whole linked program at each consult boundary; the lazy mode
    /// compiles one module per predicate as it crosses the threshold. Either
    /// way a module is compiled once: a call or a backtrack into a sibling
    /// module is a tail call inside wasm, so the grain costs nothing at run
    /// time.
    ///
    /// <para>A caller asking for a numeric threshold is asking for the lazy
    /// mode and gets it, batch off.</para></summary>
    internal static void Attach(PrologEngine engine, WasmTierSettings settings,
        int? threshold = null, bool? batch = null)
    {
        int th = threshold ?? settings.BootThreshold;
        bool bt = batch ?? settings.BootBatch;
        if (!RuntimeCaps.SupportsWasmCodegen || settings.Disabled) return;
        var store = engine.IlPromotion;
        var world = new BrowserWasmWorld { Settings = settings };
        _world = world;
        var env = new EngineWasmCompileEnv();
        store.Wasm = new WasmPromotionStore(store)
        {
            Threshold = th,
            CompileAllOnConsult = bt,
            Promoter = (pred, linkedBase) =>
                Promote(store, world, env, pred, linkedBase),
            BatchPromoter = candidates =>
                PromoteBatch(store, world, env, candidates),
            BatchStarting = n =>
            {
                // Only a build worth waiting for gets a line. A handful of
                // predicates compiles faster than the notice takes to read,
                // and the batch may then refuse them all and report zero —
                // the most annoying way to say nothing happened.
                if (n < AnnounceFloor) return;
                AnnouncedBatch = true;
                WebShumwayApp.WriteNoteToPage(
                    $"% compiling {n} predicates to WebAssembly...\n");
            },
        };
        // A dynamic predicate's snapshot compiles on a pool thread, and the
        // predicate runs its bytecode until the module is there: compiled
        // where it is called, a table of hundreds of clauses stopped the
        // goal for seconds (ADR-054, amendment).
        store.Wasm.SnapshotCompiler = (snapshot, digest, done) =>
            WasmBundleTier.CompileSnapshotAside(engine, world, snapshot, digest, done,
                work => Task.Run(work));
        // A relink moved predicates out from under their modules: their rows
        // go to zero (a marker of theirs falls back to bytecode) and the
        // baked callers of each go with it. The modules stay: a re-promotion
        // compiles a fresh one against live addresses.
        store.Wasm.StaleEvicted = world.Evict;
        // A dynamic predicate's snapshot (ADR-054) leaves new calls on its
        // first mutation and stays for the calls running in it.
        store.Wasm.ShadowRetired = world.Retire;
        // A relink moved the code: the world translates at its boundaries.
        store.Wasm.LiveRefreshed = world.RefreshLiveAddresses;
        // A loaded bundle's wasm module (shumway-link --wasm) installs into
        // this world at the next link, instead of compiling its predicates.
        store.Wasm.BundleInstaller = (eng, bytes, linked) => WasmBundleTier.Install(eng, world, bytes, linked);
    }

    /// <summary>The jit_compile(all) path: the whole candidate set in one
    /// module. A candidate the compiler refuses must not take the batch
    /// down: on a failed build each candidate is test-compiled alone and the
    /// refusals are marked unpromotable; the survivors build together.</summary>
    private static int PromoteBatch(IlPromotionStore store, BrowserWasmWorld world,
        EngineWasmCompileEnv env,
        List<(CompiledPredicate Pred, int Addr)> candidates)
    {
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            var members = new List<WasmGroupMember>();
            foreach (var (pred, addr) in candidates)
                members.Add(new WasmGroupMember(pred, addr,
                    store.FloatPoolProvider?.Invoke(pred.FunctorId),
                    store.ImagePoolProvider?.Invoke(pred.FunctorId)));
            try
            {
                InstallLessOversize(store, world, ref members, env);
            }
            catch (WasmRegisterException)
            {
                // The browser refused the module — too big, most likely.
                // Nothing was installed; the members are individually fine.
                return 0;
            }
            catch (WasmCompileException)
            {
                // Sort the poisoners out one by one, then build the rest. The
                // refusals almost always come before emission, so they are
                // found there; a module per member only for one that is not.
                var good = new List<WasmGroupMember>();
                foreach (var m in members)
                {
                    string? why = WasmPredicateCompiler.RefusalBeforeEmit(m, env,
                        world.Settings.Cps, world.Settings.Grain);
                    if (why is null) good.Add(m);
                    else store.Wasm?.MarkUnpromotable(m.Predicate.FunctorId, why);
                }
                if (good.Count == 0) return 0;
                try { InstallLessOversize(store, world, ref good, env); }
                catch (WasmRegisterException) { return 0; }
                catch (WasmCompileException)
                {
                    var compiled = new List<WasmGroupMember>();
                    foreach (var m in good)
                    {
                        try
                        {
                            WasmPredicateCompiler.CompileGroup(
                                new List<WasmGroupMember> { m }, env,
                                cps: world.Settings.Cps, grain: world.Settings.Grain);
                            compiled.Add(m);
                        }
                        catch (WasmCompileException ex)
                        {
                            store.Wasm?.MarkUnpromotable(m.Predicate.FunctorId, ex.Message);
                        }
                    }
                    if (compiled.Count == 0) return 0;
                    // Individually fine but jointly refused should not happen;
                    // if it does, nothing is installed.
                    try { InstallLessOversize(store, world, ref compiled, env); }
                    catch (WasmCompileException) { return 0; }
                    good = compiled;
                }
                members = good;
            }
            foreach (var m in members)
            {
                store.RegisterBoundDelegate(m.Predicate.FunctorId,
                    new WasmTierDelegate(m.Predicate.FunctorId, world).Invoke);
                store.Wasm?.NoteInstalled(m.Predicate.FunctorId, m.Bias,
                    m.Predicate);
            }
            return members.Count;
        }
        finally
        {
            DiagCompileTicks += Stopwatch.GetTimestamp() - t0;
            DiagCompileBuilds++;
        }
    }

    /// <summary>Wall time spent compiling modules, and how many — the cost
    /// side of the tier, reported by jit_compile(status). Mono-interpreted
    /// C#, so this is the dominant promotion cost in the browser.</summary>
    internal static long DiagCompileTicks;
    internal static int DiagCompileBuilds;

    private static PredicateDelegate? Promote(IlPromotionStore store,
        BrowserWasmWorld world, EngineWasmCompileEnv env,
        CompiledPredicate pred, int linkedBase)
    {
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            var candidate = new WasmGroupMember(pred, linkedBase,
                store.FloatPoolProvider?.Invoke(pred.FunctorId),
                store.ImagePoolProvider?.Invoke(pred.FunctorId));
            Install(store, world, new List<WasmGroupMember> { candidate }, env);
            return new WasmTierDelegate(pred.FunctorId, world).Invoke;
        }
        catch (WasmRegisterException)
        {
            return null;
        }
        catch (WasmCompileException ex)
        {
            // A refusal is the backend declining a shape it does not
            // translate yet, and that reason is its actionable part.
            store.Wasm?.MarkUnpromotable(pred.FunctorId, ex.Message);
            return null;
        }
        finally
        {
            DiagCompileTicks += Stopwatch.GetTimestamp() - t0;
            DiagCompileBuilds++;
        }
    }

    /// <summary>What became of the stdlib bundle's wasm module at boot —
    /// surfaced by jit_compile(status), because boot-time page writes
    /// predate the console.</summary>
    internal static string BundleInstallNote = "no bundle module";

    // Set by BatchStarting so the tick can close the notice it opened: a
    // "compiling..." with no answer under it reads as a hang.
    internal static bool AnnouncedBatch;

    /// <summary>Batches smaller than this compile without saying so.</summary>
    private const int AnnounceFloor = 5;

    /// <summary>(caller functor, callee functor) to call sites, from the last
    /// module built: the evidence for whether a group could be split along
    /// some module boundary. Static, so it costs nothing at run time.</summary>
    internal static IReadOnlyDictionary<(int Caller, int Callee), int> LastCallSites
        = new Dictionary<(int, int), int>();

    /// <summary>Compiles the members as one module against the id the world
    /// will give it, and installs it. Throws before installing anything.</summary>
    /// <summary><see cref="Install"/>, less each member whose function comes
    /// out larger than a browser takes: it stays on Tier-0, and the rest is
    /// built again without it.</summary>
    private static void InstallLessOversize(IlPromotionStore store, BrowserWasmWorld world,
        ref List<WasmGroupMember> members, EngineWasmCompileEnv env)
    {
        while (members.Count > 0)
        {
            try
            {
                Install(store, world, members, env);
                return;
            }
            catch (WasmOversizeException oversize)
            {
                var rest = members.FindAll(m => m.Predicate.FunctorId != oversize.FunctorId);
                if (rest.Count == members.Count) throw;
                store.Wasm?.MarkUnpromotable(oversize.FunctorId, oversize.Message);
                members = rest;
            }
        }
    }

    private static void Install(IlPromotionStore store, BrowserWasmWorld world,
        List<WasmGroupMember> members, EngineWasmCompileEnv env)
    {
        var entry = WasmPredicateCompiler.CompileGroup(members, env,
            moduleId: world.NextModuleId,
            cps: world.Settings.Cps, grain: world.Settings.Grain);
        var entryAddr = new Dictionary<int, int>(members.Count);
        foreach (var m in members)
            entryAddr[m.Predicate.FunctorId] = m.Bias;
        var displaced = entry.InstallInto(world, entryAddr);
        if (displaced.Count > 0) store.Wasm?.Displaced(displaced);
        LastCallSites = entry.CallSites;
    }
}

/// <summary>The browser measurement: two engines side by side, one with the
/// wasm tier attached at threshold 1 and one plain Tier-0, over the counter,
/// nrev and tak, correctness cross-checked first. Reached via the page hash
/// <c>#wasmtier</c>.</summary>
internal static partial class WebShumwayApp
{
    private const string TierProbeCorpus = """
        loop(0).
        loop(N) :- N > 0, N1 is N - 1, loop(N1).
        app([], L, L).
        app([H|T], L, [H|R]) :- app(T, L, R).
        nrev([], []).
        nrev([H|T], R) :- nrev(T, RT), app(RT, [H], R).
        range(N, N, [N]) :- !.
        range(I, N, [I|T]) :- I < N, I1 is I + 1, range(I1, N, T).
        tak(X, Y, Z, A) :- X =< Y, !, A = Z.
        tak(X, Y, Z, A) :-
            X1 is X - 1, tak(X1, Y, Z, A1),
            Y1 is Y - 1, tak(Y1, Z, X, A2),
            Z1 is Z - 1, tak(Z1, X, Y, A3),
            tak(A1, A2, A3, A).
        """;

    [JSExport]
    internal static async Task<string> WasmTierProbe(int rounds)
        => await Task.Run(() =>
        {
            var report = new StringBuilder();
            try
            {
                var tiered = new PrologEngine();
                tiered.ConsultString(TierProbeCorpus);
                tiered.IlPromotion.Threshold = 0;
                BrowserWasmTier.Attach(tiered, Tier, threshold: 1);
                if (tiered.IlPromotion.Wasm is null)
                    return "wasm tier NOT attached: the capability is off\n";

                var plain = new PrologEngine();
                plain.ConsultString(TierProbeCorpus);

                // Correctness first, on both.
                foreach (var goal in new[]
                {
                    "loop(1000).",
                    "range(1, 30, L), nrev(L, R), R = [30|_], length(R, 30).",
                    "tak(18, 12, 6, 7).",
                })
                {
                    WriteToPage($"[tier] goal {goal}\n");
                    bool a = tiered.Query(goal).Success;
                    WriteToPage($"[tier]   tiered => {a}\n");
                    bool b = plain.Query(goal).Success;
                    report.Append(a && b ? "ok      " : $"MISMATCH tier={a} plain={b} ")
                          .Append(goal).Append('\n');
                    if (!a || !b) return report.ToString();
                }
                int promoted = tiered.IlPromotion.PromotedFunctorIds().Count();
                report.Append("promoted predicates: ").Append(promoted).Append('\n');

                // Attribute nrev: verdict tally + a wall/call/stage time split.
                WasmTierDelegate.ResetDiag();
                BrowserWasmWorld.DiagCallTicks = 0;
                BrowserWasmWorld.DiagStageTicks = 0;
                var dsw = Stopwatch.StartNew();
                tiered.Query("range(1, 200, L), nrev(L, _).");
                dsw.Stop();
                double callMs = BrowserWasmWorld.DiagCallTicks * 1000.0 / Stopwatch.Frequency;
                double stageMs = BrowserWasmWorld.DiagStageTicks * 1000.0 / Stopwatch.Frequency;
                report.Append($"nrev diag: chains={WasmTierDelegate.DiagEntries} "
                    + $"switches={WasmTierDelegate.DiagSwitches} "
                    + $"deopts={WasmTierDelegate.DiagDeopts} "
                    + $"builtins={WasmTierDelegate.DiagBuiltins} "
                    + $"tailexits={WasmTierDelegate.DiagTailExits}\n");
                report.Append($"nrev time: wall={dsw.Elapsed.TotalMilliseconds:F1} ms, "
                    + $"inWasm={callMs:F1} ms, stage={stageMs:F1} ms, "
                    + $"glue={dsw.Elapsed.TotalMilliseconds - callMs - stageMs:F1} ms\n");

                WasmTierDelegate.ResetDiag();
                BrowserWasmWorld.DiagCallTicks = 0;
                BrowserWasmWorld.DiagStageTicks = 0;
                var tsw = Stopwatch.StartNew();
                tiered.Query("tak(14, 10, 4, _).");
                tsw.Stop();
                double tcallMs = BrowserWasmWorld.DiagCallTicks * 1000.0 / Stopwatch.Frequency;
                double tstageMs = BrowserWasmWorld.DiagStageTicks * 1000.0 / Stopwatch.Frequency;
                report.Append($"tak14 diag: chains={WasmTierDelegate.DiagEntries} "
                    + $"switches={WasmTierDelegate.DiagSwitches} "
                    + $"deopts={WasmTierDelegate.DiagDeopts} "
                    + $"builtins={WasmTierDelegate.DiagBuiltins} "
                    + $"tailexits={WasmTierDelegate.DiagTailExits}\n");
                report.Append($"tak14 time: wall={tsw.Elapsed.TotalMilliseconds:F1} ms, "
                    + $"inWasm={tcallMs:F1} ms, stage={tstageMs:F1} ms, "
                    + $"glue={tsw.Elapsed.TotalMilliseconds - tcallMs - tstageMs:F1} ms\n");

                rounds = Math.Max(1, rounds);
                double Median(PrologEngine e, string goal)
                {
                    double best = double.MaxValue;
                    for (int r = 0; r < rounds; r++)
                    {
                        var sw = Stopwatch.StartNew();
                        if (!e.Query(goal).Success) throw new InvalidOperationException(goal);
                        sw.Stop();
                        best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
                        // One slow round is answer enough; do not multiply it.
                        if (best > 15_000) break;
                    }
                    return best;
                }
                foreach (var (name, goal) in new (string, string)[]
                {
                    ("counter 300k", "loop(300000)."),
                    ("nrev 200 x5",
                     "range(1, 200, L), nrev(L, _), nrev(L, _), nrev(L, _), nrev(L, _), nrev(L, _)."),
                    ("tak 18,12,6", "tak(18, 12, 6, _)."),
                })
                {
                    WriteToPage($"[tier] measuring {name}\n");
                    double tt = Median(tiered, goal), pp = Median(plain, goal);
                    string line = $"{name}: tier {tt:F1} ms, tier0 {pp:F1} ms, {pp / tt:F1}x";
                    WriteToPage($"[tier] {line}\n");
                    report.Append(line).Append('\n');
                }
            }
            catch (Exception ex)
            {
                report.Append("STOPPED: ").Append(ex.GetType().Name)
                      .Append(": ").Append(ex.Message).Append('\n')
                      .Append(ex.StackTrace).Append('\n');
            }
            return report.ToString();
        }).ConfigureAwait(false);
}

/// <summary>Phase B of the wasm-tier plan: the benchmark page. Five programs
/// — the three of the tier probe plus crypt and zebra from the Van Roy suite
/// — each in its own pair of engines (the group module is the program's), a
/// correctness cross-check first, then best-of-rounds wall time for tiered
/// against plain Tier-0 and the geometric mean over the set. Reached via the
/// page hash <c>#wasmbench</c>; the report feeds
/// docs/benchmarks/browser.md.</summary>
internal static partial class WebShumwayApp
{
    private const string CryptSource = """
        crypt([O, N, E, T, W]) :-
            digit(O), O > 0,
            digit(N), N \== O,
            digit(E), E \== O, E \== N,
            digit(T), T > 0, T \== O, T \== N, T \== E,
            digit(W), W \== O, W \== N, W \== E, W \== T,
            100*O + 10*N + E
          + 100*O + 10*N + E
          =:= 100*T + 10*W + O.
        digit(0). digit(1). digit(2). digit(3). digit(4).
        digit(5). digit(6). digit(7). digit(8). digit(9).
        cbench(0) :- !.
        cbench(N) :- crypt(_), !, N1 is N - 1, cbench(N1).
        """;

    private const string ZebraSource = """
        zebra(Houses, Zebra, Water) :-
            Houses = [house(_, _, _, _, _), house(_, _, _, _, _),
                      house(_, _, _, _, _), house(_, _, _, _, _),
                      house(_, _, _, _, _)],
            member_(house(red, english, _, _, _), Houses),
            member_(house(_, spanish, dog, _, _), Houses),
            member_(house(green, _, _, coffee, _), Houses),
            member_(house(_, ukrainian, _, tea, _), Houses),
            right_of(house(green, _, _, _, _), house(ivory, _, _, _, _), Houses),
            member_(house(_, _, snails, _, winston), Houses),
            member_(house(yellow, _, _, _, kools), Houses),
            middle(house(_, _, _, milk, _), Houses),
            first(house(_, norwegian, _, _, _), Houses),
            next_to(house(_, _, _, _, chesterfield), house(_, _, fox, _, _), Houses),
            next_to(house(_, _, _, _, kools), house(_, _, horse, _, _), Houses),
            member_(house(_, _, _, orange_juice, lucky_strike), Houses),
            member_(house(_, japanese, _, _, parliaments), Houses),
            next_to(house(_, norwegian, _, _, _), house(blue, _, _, _, _), Houses),
            member_(house(_, Zebra, zebra, _, _), Houses),
            member_(house(_, Water, _, water, _), Houses).
        member_(X, [X|_]).
        member_(X, [_|T]) :- member_(X, T).
        right_of(A, B, [B, A | _]).
        right_of(A, B, [_|T]) :- right_of(A, B, T).
        next_to(A, B, [A, B | _]).
        next_to(A, B, [B, A | _]).
        next_to(A, B, [_|T]) :- next_to(A, B, T).
        first(X, [X|_]).
        middle(X, [_, _, X, _, _]).
        zbench(0) :- !.
        zbench(N) :- zebra(_, _, _), !, N1 is N - 1, zbench(N1).
        """;

    private sealed record BenchProgram(
        string Name, string Source, string CheckGoal, string BenchGoal);

    private static readonly BenchProgram[] BenchPrograms =
    {
        new("counter 300k", TierProbeCorpus,
            "loop(1000).", "loop(300000)."),
        new("nrev 200 x5", TierProbeCorpus,
            "range(1, 30, L), nrev(L, R), R = [30|_], length(R, 30).",
            "range(1, 200, L), nrev(L, _), nrev(L, _), nrev(L, _), nrev(L, _), nrev(L, _)."),
        new("tak 18,12,6", TierProbeCorpus,
            "tak(18, 12, 6, 7).", "tak(18, 12, 6, _)."),
        new("crypt x10", CryptSource,
            "crypt([O, N, E, T, W]), 200*O + 20*N + 2*E =:= 100*T + 10*W + O.",
            "cbench(10)."),
        new("zebra x10", ZebraSource,
            "zebra(_, Z, W), Z == japanese, W == norwegian.",
            "zbench(10)."),
    };

    [JSExport]
    internal static async Task<string> WasmBenchProbe(int rounds)
        => await Task.Run(() =>
        {
            var report = new StringBuilder();
            rounds = Math.Max(1, rounds);
            var speedups = new List<double>();
            try
            {
                foreach (var prog in BenchPrograms)
                {
                    WriteToPage($"[bench] {prog.Name}: engines up\n");
                    var tiered = new PrologEngine();
                    tiered.ConsultString(prog.Source);
                    tiered.IlPromotion.Threshold = 0;
                    BrowserWasmTier.Attach(tiered, Tier, threshold: 1);
                    if (tiered.IlPromotion.Wasm is null)
                        return "wasm tier NOT attached: the capability is off\n";
                    var plain = new PrologEngine();
                    plain.ConsultString(prog.Source);

                    // Correctness on both, and it doubles as the warmup that
                    // promotes the tiered engine's group.
                    bool a = tiered.Query(prog.CheckGoal).Success;
                    bool b = plain.Query(prog.CheckGoal).Success;
                    if (!a || !b)
                    {
                        report.Append($"MISMATCH {prog.Name}: tier={a} plain={b} "
                            + prog.CheckGoal).Append('\n');
                        continue;
                    }

                    WasmTierDelegate.ResetDiag();
                    double tt = BenchMedian(tiered, prog.BenchGoal, rounds);
                    long entries = WasmTierDelegate.DiagEntries;
                    long deopts = WasmTierDelegate.DiagDeopts;
                    long builtins = WasmTierDelegate.DiagBuiltins;
                    long tails = WasmTierDelegate.DiagTailExits;
                    double pp = BenchMedian(plain, prog.BenchGoal, rounds);
                    int promoted = tiered.IlPromotion.PromotedFunctorIds().Count();
                    double speedup = pp / tt;
                    speedups.Add(speedup);
                    string line = $"{prog.Name}: tier {tt:F1} ms, tier0 {pp:F1} ms, "
                        + $"{speedup:F1}x  (promoted={promoted} entries={entries} "
                        + $"deopts={deopts} builtinExits={builtins} tailExits={tails})";
                    WriteToPage($"[bench] {line}\n");
                    report.Append(line).Append('\n');
                }
                if (speedups.Count > 0)
                {
                    double geo = Math.Exp(speedups.Sum(Math.Log) / speedups.Count);
                    report.Append($"geomean over {speedups.Count}: {geo:F1}x\n");
                }
            }
            catch (Exception ex)
            {
                report.Append("STOPPED: ").Append(ex.GetType().Name)
                      .Append(": ").Append(ex.Message).Append('\n')
                      .Append(ex.StackTrace).Append('\n');
            }
            return report.ToString();
        }).ConfigureAwait(false);

    /// <summary>The boards.pl shape: clpfd labeling, where the tier has to
    /// carry a library of hundreds of predicates besides the user's own.
    /// </summary>
    private const string GrainCorpus = """
        :- use_module(library(clpfd)).
        qn(N, Qs) :- length(Qs, N), Qs ins 1..N, all_distinct(Qs), qdiag(Qs).
        qdiag([]).  qdiag([Q|Qs]) :- qoff(Q, Qs, 1), qdiag(Qs).
        qoff(_, [], _).
        qoff(Q, [R|Rs], D) :- Q + D #\= R, R + D #\= Q, D1 is D + 1, qoff(Q, Rs, D1).
        qsolve(N, Qs) :- qn(N, Qs), labeling([ff], Qs), !.
        """;

    /// <summary>clpr: the library whose store is floats and whose hot
    /// builtin is attribute access. On the desktop world it measured far
    /// slower than Tier-0, but that world copies the live heap into linear
    /// memory on every chain entry while the browser pins the engine's own
    /// arrays -- so the desktop number says nothing about this one, and this
    /// is the one that counts.</summary>
    private const string ClprCorpus = """
        :- use_module(library(clpr)).
        csolve(0) :- !.
        csolve(N) :- {X + Y =:= 10, X - Y =:= 2}, X =:= 6.0, Y =:= 4.0,
                     M is N - 1, csolve(M).
        """;

    private sealed record GrainProgram(string Name, string Source, string Goal);

    private static readonly GrainProgram[] GrainPrograms =
    {
        new("nrev 200 x5", TierProbeCorpus,
            "range(1, 200, L), nrev(L, _), nrev(L, _), nrev(L, _), nrev(L, _), nrev(L, _)."),
        new("tak 18,12,6", TierProbeCorpus, "tak(18, 12, 6, _)."),
        new("zebra x10", ZebraSource, "zbench(10)."),
        new("clpr x200", ClprCorpus, "csolve(200)."),
        new("clpr x400", ClprCorpus, "csolve(400)."),
    };

    private static GrainProgram QueensProgram(int n)
        => new($"queens {n} (clpfd)", GrainCorpus, $"qsolve({n}, _).");

    /// <summary>The grain measurement: the same programs under the batch
    /// mode (one module per consult) and the lazy mode (one module per
    /// promoted predicate), against Tier-0. What it answers is whether N
    /// small modules cost anything at run time -- hops, host switches,
    /// deopts, the timings -- and what promoting one at a time costs in
    /// compile and registration against the batch, on the same program.
    ///
    /// <para>Every engine here boots the way the page boots: from the stdlib
    /// bundle, with its baked wasm module installed. That is the whole
    /// premise of the comparison, and it used to be simulated (the b* modes
    /// compiled the prelude into one module first) because the bake did not
    /// exist yet. With it real, what the batch compiles at a consult is the
    /// USER's predicates and nothing else.</para></summary>
    [JSExport]
    internal static async Task<string> WasmGrainProbe(int rounds, int queens, string only)
        => await Task.Run(() =>
        {
            var report = new StringBuilder();
            // Leads the report, because everything below is read wrongly
            // without it: a bundle that did not install leaves every
            // predicate to compile live, which shows as a consult an order
            // of magnitude slower and as figures that look like a
            // regression in whatever was changed last.
            report.Append("bundle: ").AppendLine(BrowserWasmTier.BundleInstallNote);
            // And this leads it for the same reason, only worse: without the
            // counters every tally below reads zero, and a report of zeros is
            // indistinguishable from a run that never left the module. The
            // only other tell is that `glue` comes out negative, since it is
            // what remains after subtracting a delegate figure nothing
            // counted -- which asks the reader to notice a minus sign.
            //
            // Twice now a page was published with the tier flag and not this
            // one, and read as a clean run both times.
            if (!WasmTierDelegate.DiagCompiledIn)
                report.AppendLine(
                    "COUNTERS OFF: this build did not compile them, so every "
                    + "tally below is zero because nobody counted, not because "
                    + "nothing happened. No deopt ranking and no guard "
                    + "histogram. Republish with -p:ShumwayDiag=true. "
                    + "The times are real.");
            rounds = Math.Max(1, rounds);
            try
            {
                var programs = queens > 0
                    ? GrainPrograms.Append(QueensProgram(queens)).ToArray()
                    : GrainPrograms;
                foreach (var prog in programs)
                {
                    // only = "<program substring>/<mode>" narrows the matrix
                    // (a hang hunt wants one cell, not the whole grid).
                    string[] sel = only.Split('/');
                    if (sel[0].Length > 0 && !prog.Name.Contains(sel[0])) continue;
                    WriteToPage($"[grain] {prog.Name}\n");
                    report.Append($"== {prog.Name}: {prog.Goal}\n");
                    double tier0 = 0;
                    foreach (string mode in new[] { "tier0", "batch", "eager", "lazy" })
                    {
                        if (sel.Length > 1 && sel[1].Length > 0 && mode != sel[1]) continue;
                        var engine = WebShumwayApp.EngineFromStdlib(announce: false);
                        engine.IlPromotion.Threshold = 0;
                        WasmTierDelegate.ResetDiag();
                        BrowserWasmTier.DiagCompileTicks = 0;
                        BrowserWasmTier.DiagCompileBuilds = 0;
                        BrowserWasmWorld.DiagRegisterTicks = 0;
                        long t0 = Stopwatch.GetTimestamp();
                        if (mode != "tier0")
                        {
                            BrowserWasmTier.Attach(engine, Tier, threshold: 1, batch: true);
                            if (engine.IlPromotion.Wasm is null)
                                return "wasm tier NOT attached: the capability is off\n";
                            // The stdlib's baked module, installed as the page
                            // installs it: the grain question is then about the
                            // USER's predicates, which is all that is left to
                            // compile in the browser.
                            WebShumwayApp.InstallBundleWasm(engine, Tier);
                            engine.IlPromotion.Wasm.CompileAllOnConsult = mode is "batch";
                        }
                        engine.ConsultString(prog.Source);
                        // The batch compiles at the boundary the page ticks;
                        // eager does the same set one module per predicate;
                        // the lazy mode compiles inside the first run.
                        int batched = mode switch
                        {
                            "batch" => engine.IlPromotion.Wasm!.CompileAllTick(engine),
                            "eager" => engine.IlPromotion.Wasm!.PromoteAllStaticsIndividually(engine),
                            _ => 0,
                        };
                        double consultMs = (Stopwatch.GetTimestamp() - t0) * 1000.0
                                         / Stopwatch.Frequency;
                        var first = Stopwatch.StartNew();
                        bool ok = engine.Query(prog.Goal).Success;
                        if (!ok)
                        {
                            report.Append($"  {mode}: FAILED {prog.Goal}\n");
                            continue;
                        }
                        first.Stop();
                        double compileMs = BrowserWasmTier.DiagCompileTicks * 1000.0
                                         / Stopwatch.Frequency;
                        double registerMs = BrowserWasmWorld.DiagRegisterTicks * 1000.0
                                          / Stopwatch.Frequency;
                        int builds = BrowserWasmTier.DiagCompileBuilds;
                        int promoted = engine.IlPromotion.PromotedFunctorIds().Count();

                        WasmTierDelegate.ResetDiag();
                        Shumway.Interpreter.BytecodeInterpreter.ResetRunTicks();
                        BrowserWasmWorld.DiagCallTicks = 0;
                        BrowserWasmWorld.DiagStageTicks = 0;
                        double best = BenchMedian(engine, prog.Goal, rounds);
                        if (mode == "tier0") tier0 = best;
                        string line = mode == "tier0"
                            ? $"  tier0: {best:F1} ms (first run {first.Elapsed.TotalMilliseconds:F0} ms)"
                            : $"  {mode}: {best:F1} ms, {tier0 / best:F1}x"
                              + $" (first run {first.Elapsed.TotalMilliseconds:F0} ms;"
                              + $" consult {consultMs:F0} ms"
                              + (mode is "batch" or "eager" ? $" incl. {batched} batched" : "") + ")\n"
                              + $"    promoted={promoted} modules={BrowserWasmTier.ModuleCount()}"
                              + $" rows={BrowserWasmTier.ResumeRows()}"
                              + $" bytes={BrowserWasmTier.ModuleBytes():N0}"
                              + $" builds={builds} compile={compileMs:F0} ms register={registerMs:F0} ms\n"
                              + $"    per run: chains={WasmTierDelegate.DiagEntries}"
                              + $" hops={WasmTierDelegate.DiagInWasmHops}"
                              + $" switches={WasmTierDelegate.DiagSwitches}"
                              + $" foreignExits={WasmTierDelegate.DiagForeignExits}"
                              + $" deopts={WasmTierDelegate.DiagDeopts}"
                              + $" builtinExits={WasmTierDelegate.DiagBuiltins}"
                              + $" tailExits={WasmTierDelegate.DiagTailExits}"
                              + $"\n    builtins: " + string.Join(" ",
                                  WasmTierDelegate.BuiltinFailRanking().Take(20)
                                      .Select(r => $"{r.Name}/{r.Arity}={r.Hits}(fail {r.Fails})"))
                              + $"\n    time: wall={best:F0} ms"
                              + $" delegate={WasmTierDelegate.DiagDelegateTicks * 1000.0 / Stopwatch.Frequency:F0}"
                              + $" (inWasm={BrowserWasmWorld.DiagCallTicks * 1000.0 / Stopwatch.Frequency:F0}"
                              + $" stage={BrowserWasmWorld.DiagStageTicks * 1000.0 / Stopwatch.Frequency:F0}"
                              + $" builtins={WasmTierDelegate.DiagBuiltinTicks * 1000.0 / Stopwatch.Frequency:F0}"
                              + $" glue={(WasmTierDelegate.DiagDelegateTicks - BrowserWasmWorld.DiagCallTicks - BrowserWasmWorld.DiagStageTicks - WasmTierDelegate.DiagBuiltinTicks) * 1000.0 / Stopwatch.Frequency:F0})"
                              + $" interp={Shumway.Interpreter.BytecodeInterpreter.DiagRunTicks * 1000.0 / Stopwatch.Frequency - WasmTierDelegate.DiagDelegateTicks * 1000.0 / Stopwatch.Frequency:F0}"
                              + $" setup+answer={best - Shumway.Interpreter.BytecodeInterpreter.DiagRunTicks * 1000.0 / Stopwatch.Frequency:F0} ms"
                              + $" (over {rounds} rounds)"
                              // The two buckets above account for about a
                              // third of the wall time; the rest is the host,
                              // and the deopts are the half of it nothing has
                              // ever attributed. Queens 12 takes 19,029 of
                              // them per run, against 23,594 builtin exits,
                              // and each hands control to the interpreter
                              // rather than just running C# and returning.
                              + "\n" + BrowserWasmTier.DeoptRankingReport(engine).TrimEnd('\n')
                              + "\n" + BrowserWasmTier.ForeignRankingReport(engine) + BrowserWasmTier.BuiltinCallerReport() + BrowserWasmTier.AreaReport() + BrowserWasmTier.TimingReport() + BrowserWasmTier.CompactReport() + BrowserWasmTier.ExhaustionReport().TrimEnd('\n');
                        WriteToPage($"[grain] {line.Replace("\n", " | ")}\n");
                        report.Append(line).Append('\n');
                    }
                }
            }
            catch (Exception ex)
            {
                report.Append("STOPPED: ").Append(ex.GetType().Name)
                      .Append(": ").Append(ex.Message).Append('\n')
                      .Append(ex.StackTrace).Append('\n');
            }
            return report.ToString();
        }).ConfigureAwait(false);

    private static double BenchMedian(PrologEngine e, string goal, int rounds)
    {
        double best = double.MaxValue;
        for (int r = 0; r < rounds; r++)
        {
            var sw = Stopwatch.StartNew();
            if (!e.Query(goal).Success) throw new InvalidOperationException(goal);
            sw.Stop();
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
            if (best > 20_000) break;   // one slow round is answer enough
        }
        return best;
    }
}

/// <summary>The REPL's runtime switch for the wasm tier: the page answers the
/// pseudo-goal <c>jit_compile.</c> (and its variants) by calling here, the
/// way <c>restart.</c> is answered by the page. Attaching to the live engine
/// is safe between queries — nothing already running changes, the next
/// dispatches start counting. "off" stops further promotion; what already
/// promoted keeps running as wasm (detaching delegates under a live wasm
/// choice point would break its redo), and <c>restart.</c> is the full off:
/// a fresh engine has no tier attached.</summary>
internal static partial class WebShumwayApp
{
    [JSExport]
    internal static Task<string> JitCompileControl(string command)
        => OnEngine(() =>
        {
            if (!Shumway.Core.RuntimeCaps.SupportsWasmCodegen)
                return "% jit_compile: the capability is off in this build\n";
            var engine = S.TopLevel?.Engine;
            if (engine is null) return "% jit_compile: no engine\n";
            var store = engine.IlPromotion;

            // The area trace: armed around one stage, dumped after it.
            // Both tiers sample into the same ring, so two dumps of the
            // same goal can be laid side by side.
            if (command == "trace on")
            {
                Shumway.Core.Diagnostics.AreaTrace.Reset();
                Shumway.Core.Diagnostics.AreaTrace.Enabled = true;
                return "% area trace: armed" + System.Environment.NewLine;
            }
            if (command == "trace off")
            {
                Shumway.Core.Diagnostics.AreaTrace.Enabled = false;
                return "% area trace: off" + System.Environment.NewLine;
            }
            if (command == "trace dump")
                return Shumway.Core.Diagnostics.AreaTrace.Dump();

            // The propagation trace: every attribute write, in order.
            if (command == "attrs on")
            {
                Shumway.Core.Diagnostics.AttrTrace.Reset();
                Shumway.Core.Diagnostics.AttrTrace.Enabled = true;
                return "% attr trace: armed" + System.Environment.NewLine;
            }
            if (command == "attrs off")
            {
                Shumway.Core.Diagnostics.AttrTrace.Enabled = false;
                return "% attr trace: off" + System.Environment.NewLine;
            }
            if (command == "attrs dump")
                return Shumway.Core.Diagnostics.AttrTrace.Dump();
            if (command == "live dump")
                return (Shumway.Core.Diagnostics.AttrTrace.LiveSnapshot ?? "(never counted)")
                       + System.Environment.NewLine;

            // What =../2 is handed, call by call.
            if (command == "shapes on")
            {
                Shumway.Core.Diagnostics.CallShapeTrace.Reset();
                Shumway.Core.Diagnostics.CallShapeTrace.Enabled = true;
                return "% call-shape trace: armed" + System.Environment.NewLine;
            }
            if (command == "shapes off")
            {
                Shumway.Core.Diagnostics.CallShapeTrace.Enabled = false;
                return "% call-shape trace: off" + System.Environment.NewLine;
            }
            if (command == "shapes dump")
                return Shumway.Core.Diagnostics.CallShapeTrace.Dump();

            // The attributed-variable cell lifecycle.
            if (command == "cells on")
            {
                Shumway.Core.Diagnostics.AttVarCellTrace.Reset();
                Shumway.Core.Diagnostics.AttVarCellTrace.Enabled = true;
                return "% cell trace: armed" + System.Environment.NewLine;
            }
            if (command == "cells off")
            {
                Shumway.Core.Diagnostics.AttVarCellTrace.Enabled = false;
                return "% cell trace: off" + System.Environment.NewLine;
            }
            if (command == "cells dump")
                return Shumway.Core.Diagnostics.AttVarCellTrace.Dump();

            // Choice points: pushed, committed to, gone back to.
            if (command == "commits on")
            {
                Shumway.Core.Diagnostics.CommitTrace.Reset();
                Shumway.Core.Diagnostics.CommitTrace.Enabled = true;
                // The emitter has to be armed before the modules are
                // compiled, or they carry no trace sites at all.
                Shumway.Compiler.Wasm.WasmPredicateCompiler.TraceCommits = true;
                return "% commit trace: armed" + System.Environment.NewLine;
            }
            if (command == "commits off")
            {
                Shumway.Core.Diagnostics.CommitTrace.Enabled = false;
                return "% commit trace: off" + System.Environment.NewLine;
            }
            if (command == "commits dump")
                return Shumway.Core.Diagnostics.CommitTrace.Dump();



            // The builtin calls in order. The tier open-codes some, so a
            // raw diff of the two sequences differs for that reason alone;
            // the names are printed so a comparison can drop the open-coded
            // ones from both sides before looking.
            if (command == "seq dump")
            {
                var seq = Shumway.Core.Diagnostics.BuiltinTally.Sequence();
                var sb3 = new System.Text.StringBuilder();
                sb3.Append("# ").Append(seq.Count).Append(" calls in order")
                   .Append(System.Environment.NewLine);
                for (int i = 0; i < seq.Count; i++)
                {
                    string bn;
                    try
                    {
                        var e4 = Shumway.Builtins.BuiltinsRegistry.GetById(seq[i].Id);
                        bn = e4.Name + "/" + e4.Arity;
                    }
                    catch (System.Exception) { bn = "?id" + seq[i].Id; }
                    sb3.Append(i).Append(' ').Append(bn).Append(' ')
                       .Append(seq[i].Cells).Append(System.Environment.NewLine);
                }
                return sb3.ToString();
            }



            // The builtin tally both tiers write, so the same goal gives
            // two numbers that can be subtracted.
            if (command == "builtins on")
            {
                Shumway.Core.Diagnostics.BuiltinTally.Reset();
                Shumway.Core.Diagnostics.BuiltinTally.Enabled = true;
                return "% builtin tally: armed" + System.Environment.NewLine;
            }
            if (command == "builtins off")
            {
                Shumway.Core.Diagnostics.BuiltinTally.Enabled = false;
                return "% builtin tally: off" + System.Environment.NewLine;
            }
            if (command == "builtins dump")
            {
                var snap = Shumway.Core.Diagnostics.BuiltinTally.Snapshot();
                var sb2 = new System.Text.StringBuilder();
                long tot = 0;
                foreach (var (_, c) in snap) tot += c;
                sb2.Append("# ").Append(tot).Append(" builtin calls, ")
                   .Append(snap.Count).Append(" distinct")
                   .Append(System.Environment.NewLine);
                for (int i = 0; i < snap.Count && i < 25; i++)
                {
                    string bn;
                    try
                    {
                        var e3 = Shumway.Builtins.BuiltinsRegistry.GetById(snap[i].Id);
                        bn = e3.Name + "/" + e3.Arity;
                    }
                    catch (System.Exception) { bn = "?id" + snap[i].Id; }
                    sb2.Append(snap[i].Calls).Append(' ').Append(bn)
                       .Append(System.Environment.NewLine);
                }
                return sb2.ToString();
            }


            if (command == "compact reset")
            {
                Shumway.Core.Diagnostics.CompactCensus.Reset();
                WasmTierDelegate.DiagDelegateTicks = 0;
                WasmTierDelegate.DiagBuiltinTicks = 0;
                BrowserWasmWorld.DiagCallTicks = 0;
                BrowserWasmWorld.DiagStageTicks = 0;
                return "% compact census: reset" + System.Environment.NewLine;
            }

            if (command == "clock")
            {
                // What one read of the clock costs here. Every time bucket
                // the diagnostic build reports is a difference of reads, and
                // in a browser a read may cross into the host: a bucket
                // measured per chain carries a few of them, so a small one
                // can be mostly clock.
                const int reads = 100_000;
                long sink = 0;
                long c0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < reads; i++) sink += Stopwatch.GetTimestamp();
                long c1 = Stopwatch.GetTimestamp();
                double ns = (c1 - c0) * 1e9 / Stopwatch.Frequency / reads;
                return $"% clock: {ns:F0} ns per Stopwatch read ({reads} reads, "
                     + $"frequency {Stopwatch.Frequency}, checksum {sink & 1})\n";
            }

            if (command == "status")
            {
                if (store.Wasm is not { } w)
                    return "% jit_compile: not attached (jit_compile. to attach)\n";
                string Name(int f)
                {
                    var (aid, ar) = Shumway.Core.FunctorTable.Lookup(f);
                    return $"{Shumway.Core.AtomTable.GetById(aid)?.Name}/{ar}";
                }
                // Status is read to find the USER's predicates. Everything
                // else folds into counts: the stdlib bundle's members, and
                // library modules (a use_module(library(clpfd)) promotes
                // hundreds of clpfd$... internals under `all`). A name's
                // module is its prefix up to the scope '$' — one more '$'
                // along when it starts with '$' ($shum_q_..., $prelude$$...).
                static string PrefixModuleOf(string name)
                {
                    int at = name.IndexOf('$', name.StartsWith('$') ? 1 : 0);
                    if (at <= 0) return "";
                    int scope = name.StartsWith('$') ? name.IndexOf('$', at + 1) : at;
                    return scope > 0 ? name[..at] : "";
                }
                // A library's exports carry no module prefix (clpfd's in/2,
                // #=/2, label/1 look exactly like user predicates), so the
                // qualified-name rule alone leaves dozens of them in the
                // list. The engine's module manifests name them.
                var exporter = new Dictionary<int, string>();
                foreach (var (modName, manifest) in engine.Modules)
                    foreach (int pf in manifest.PublicFunctors)
                        exporter[pf] = modName;
                var allPromoted = store.PromotedFunctorIds().ToList();
                var promoted = new List<string>();
                var byModule = new SortedDictionary<string, int>();
                int baked = 0;
                foreach (int f in allPromoted)
                {
                    if (w.BundleFids.Contains(f)) { baked++; continue; }
                    string name = Name(f);
                    string mod = PrefixModuleOf(name);
                    if (mod is "" && exporter.TryGetValue(f, out string? owner)) mod = owner;
                    // Compiler-generated helpers ($shum_disj_N, $shum_neg_N, the $q$
                    // query wrappers) are nobody's source predicate: they
                    // belong to whatever clause spawned them.
                    if (mod is "" or "user" && name.StartsWith('$')) mod = "generated";
                    if (mod is "" or "user") promoted.Add(name);
                    else byModule[mod] = byModule.GetValueOrDefault(mod) + 1;
                }
                var folded = byModule.Select(kv => $"{kv.Value} {kv.Key}").ToList();
                if (baked > 0) folded.Add($"{baked} baked (the stdlib and library bundles)");
                var refused = w.UnpromotableFunctorIds()
                    .Select(f => w.RefusalReason(f) is { } why
                        ? $"{Name(f)} ({why})" : Name(f))
                    .ToList();
                string report = $"% jit_compile: threshold={w.Threshold}\n"
                    + $"%   stdlib bundle wasm: {BrowserWasmTier.BundleInstallNote}\n"
                    + (w.InstallBundles ? "" : "%   bundles: off (their predicates compile like the program's own)\n")
                    + (w.RelinkEvictions > 0
                        ? $"%   relink evictions: {w.RelinkEvictions} (a library "
                          + "load moved the code; evicted predicates re-promote)\n"
                        : "")
                    + (w.ShadowPromotions > 0 || w.BakedSnapshotsHeld > 0
                        ? $"%   dynamic snapshots: {w.ShadowPromotions} promoted"
                          + (w.BakedSnapshotInstalls > 0 ? $" ({w.BakedSnapshotInstalls} from a bundle)" : "")
                          + $", {w.ShadowRetirements} retired by a mutation"
                          + (w.BakedSnapshotsHeld > 0
                              ? $", {w.BakedSnapshotsHeld} of a bundle not called yet" : "")
                          + "\n"
                        : "")
                    + (w.SnapshotCompilesRequested > 0
                        ? $"%   snapshots compiled aside: {w.SnapshotCompilesRequested} asked for "
                          + $"({w.SnapshotTakeTicks * 1000.0 / Stopwatch.Frequency:F0} ms to take them), "
                          + $"{w.CompiledSnapshotInstalls} installed "
                          + $"({w.SnapshotInstallTicks * 1000.0 / Stopwatch.Frequency:F0} ms)\n"
                        : "")
                    + $"%   promoted ({promoted.Count}"
                    + (folded.Count > 0 ? " + " + string.Join(" + ", folded) : "")
                    + $"): {string.Join(" ", promoted)}\n"
                    + $"%   refused ({refused.Count}): {string.Join(" ", refused)}\n"
                    + (WasmTierDelegate.DiagCompiledIn
                        ? "%   since the previous status:\n"
                        // Zeros here would read as measurements. They are not:
                        // nobody counted, because a diagnostic does not ship.
                        : "%   counters: NOT COMPILED IN (build with "
                          + "-p:ShumwayDiag=true)\n")
                    + $"%   chains={WasmTierDelegate.DiagEntries} "
                    + $"switches={WasmTierDelegate.DiagSwitches} "
                    + $"hops={WasmTierDelegate.DiagInWasmHops} "
                    + $"foreignExits={WasmTierDelegate.DiagForeignExits} "
                    + $"deopts={WasmTierDelegate.DiagDeopts} "
                    + $"builtinExits={WasmTierDelegate.DiagBuiltins} "
                    + $"tailExits={WasmTierDelegate.DiagTailExits}\n"
                    + $"%   modules={BrowserWasmTier.ModuleCount()} bytes={BrowserWasmTier.ModuleBytes():N0}\n"
                    + BrowserWasmTier.DeoptRankingReport(engine)
                    + BrowserWasmTier.ForeignRankingReport(engine) + BrowserWasmTier.BuiltinCallerReport() + BrowserWasmTier.AreaReport() + BrowserWasmTier.TimingReport() + BrowserWasmTier.CompactReport() + BrowserWasmTier.ExhaustionReport()
                    + BrowserWasmTier.BuiltinRankingReport()
                    + WasmCoupling.Report(engine, BrowserWasmTier.LastCallSites)
                    + $"%   compile: {BrowserWasmTier.DiagCompileBuilds} module builds, "
                    + $"{BrowserWasmTier.DiagCompileTicks * 1000.0 / Stopwatch.Frequency:F0} ms"
                    // A build after a consult explains itself; one a predicate
                    // asked for is the one worth chasing, and it needs a name.
                    + (w.LastBatchTrigger.Count > 0
                        ? $", last asked for by {BrowserWasmTier.TriggerNames(w)}\n" : "\n")
                    // The module is registered once per thread, lazily: the
                    // first chain a pool thread opens makes the browser
                    // compile the whole group before it can run anything. On
                    // a big group that is seconds, it reads as the query
                    // hanging after its output, and no other counter here
                    // shows it.
                    + "%   module registration: "
                    + $"{BrowserWasmWorld.DiagRegisterTicks * 1000.0 / Stopwatch.Frequency:F0}"
                    + " ms (per thread, on that thread's first chain)\n";
                // Every counter above is a delta since the previous status:
                // cleared on the way out, so goals can be measured one at a
                // time. A running total since boot reads as if it belonged to
                // the last query, and 136 module builds accumulated over a
                // session of them looks exactly like one query gone wrong.
                WasmTierDelegate.ResetDiag();
                BrowserWasmWorld.DiagCallTicks = 0;
                BrowserWasmWorld.DiagStageTicks = 0;
                Shumway.Interpreter.BytecodeInterpreter.ResetRunTicks();
                Activation.DiagStagingVerifyTicks = 0;
                BrowserWasmTier.DiagCompileTicks = 0;
                BrowserWasmTier.DiagCompileBuilds = 0;
                BrowserWasmWorld.DiagRegisterTicks = 0;
                return report;
            }
            // ADR-061 stage 5: the form the next build compiles to, so one page
            // can measure both (#wasmprobe=...&cps=ab).
            if (command is "cps on" or "cps budget" or "cps off")
            {
                Tier.Cps = command != "cps off";
                Tier.Grain = command == "cps budget"
                    ? WasmCpsGrain.Budget : WasmCpsGrain.EntryPoint;
                return $"% jit_compile: {command}; the next build takes it\n";
            }
            // The form the next build compiles to, as with cps: one page
            // measures both (#wasmprobe=...&ab=fallthrough).
            if (command is "fallthrough on" or "fallthrough off")
            {
                Shumway.Compiler.Wasm.WasmPredicateCompiler.FallThrough = command == "fallthrough on";
                return $"% jit_compile: {command}; the next build takes it\n";
            }
            if (command is "sharedexit on" or "sharedexit off")
            {
                Shumway.Compiler.Wasm.WasmPredicateCompiler.SharedExit = command == "sharedexit on";
                return $"% jit_compile: {command}; the next build takes it\n";
            }
            if (command is "cps" or "nocps")
            {
                var (_, report) = BrowserWasmTier.SetForm(engine, Tier, command == "cps");
                // Typed at the top level, between queries: build now, as
                // jit_compile(all) does, so the next goal runs in the form.
                if (store.Wasm is { Enabled: true, CompileAllOnConsult: true } w)
                    w.CompileAllTick(engine);
                return report;
            }
            if (command is "bundles_on" or "bundles_off")
            {
                if (store.Wasm is not { } bw)
                    return "% jit_compile: not attached (jit_compile. to attach)\n";
                bool on = command == "bundles_on";
                int moved = bw.SetBundles(on);
                return on
                    ? $"% jit_compile: bundles on; {moved} held module(s) install at the next goal\n"
                    : $"% jit_compile: bundles off; {moved} predicates left their bundle modules"
                      + " and are compiled like the program's own\n";
            }
            if (command is "off" or "none")
                return BrowserWasmTier.SetJit(engine, Tier, 0).Report;
            if (command == "all")
                return BrowserWasmTier.SetJit(engine, Tier, 1).Report;
            // "on", or a numeric threshold. Attach once; afterwards only the
            // threshold moves (re-attaching would abandon the group's members
            // while their delegates live on).
            int threshold = command == "on" ? 16
                : int.TryParse(command, out int n) && n > 0 ? n : -1;
            if (threshold < 0)
                return "% jit_compile: all | none | status | <threshold> | bundles_on | bundles_off\n";
            return BrowserWasmTier.SetJit(engine, Tier, threshold).Report;
        });

    /// <summary>Called by the page after a consult and after each completed
    /// query: under jit_compile(all) it re-runs the batch when the program
    /// changed — a consult mid-query included — so the compile always lands
    /// here, on the boundary, never inside the user's next real query. One
    /// int compare when nothing changed.</summary>
    [JSExport]
    internal static Task<int> JitCompileAllTick()
        => OnEngine(() =>
        {
            var engine = S.TopLevel?.Engine;
            if (engine?.IlPromotion.Wasm is not { CompileAllOnConsult: true } w)
                return 0;
            // The "compiling" half is announced by the store, which is the
            // first place the candidate count is known; here we only report
            // what a build actually did. Nothing to compile says nothing.
            BrowserWasmTier.AnnouncedBatch = false;
            long t0 = Stopwatch.GetTimestamp();
            int n = w.CompileAllTick(engine);
            if (BrowserWasmTier.AnnouncedBatch)
            {
                double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0
                          / Stopwatch.Frequency;
                // Name the cause. "A build happened" leaves you guessing
                // between the consult you just did and some predicate that
                // asked for one; only the second is worth chasing.
                string why = "after a consult";
                if (w.LastBatchTrigger.Count > 0)
                {
                    var names = new List<string>();
                    foreach (int f in w.LastBatchTrigger)
                    {
                        var (aid, ar) = FunctorTable.Lookup(f);
                        names.Add($"{AtomTable.GetById(aid)?.Name}/{ar}");
                        if (names.Count == 4) break;
                    }
                    why = "asked for by " + string.Join(" ", names)
                        + (w.LastBatchTrigger.Count > 4
                            ? $" and {w.LastBatchTrigger.Count - 4} more" : "");
                }
                WriteNoteToPage($"% compiled ({n} predicates, {ms:F0} ms, {why})\n");
            }
            return n;
        });
}

/// <summary>The browser refused the compiled group module (a V8 limit, an
/// instantiation failure) — the members are individually fine, so retrying
/// them one by one, as a compile refusal warrants, would burn minutes to
/// learn nothing. Callers back the group out instead.</summary>
internal sealed class WasmRegisterException(string message)
    : WasmCompileException(message);
