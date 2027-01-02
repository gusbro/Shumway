using System.Collections.Immutable;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Lexer;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Interpreter;

namespace Shumway.Embedding;

public sealed partial class PrologEngine
{
    /// <summary>Persistent literal pools (ADR-015 chunk B). One set for the
    /// engine's life, so a literal keeps a stable id across queries — the
    /// precondition for caching the static linked region, whose bytecode
    /// embeds those ids.</summary>
    internal readonly Shumway.Compiler.Wam.LiteralPools _literalPools = new();

    /// <summary>Every live query's interpreter (weak — a finished query's interp
    /// collects naturally), so mutation-time invalidation can clear a fid's
    /// <c>IlByFunctorId</c> slot in all of them (see InvalidateDynamicCache).</summary>
    internal readonly List<WeakReference<Shumway.Interpreter.BytecodeInterpreter>>
        _liveInterps = new();

    /// <summary>runtime-assert compile cache: the ClauseCompiler re-binds its
    /// pool refs at the top of every Compile, so one per engine suffices.</summary>
    private Shumway.Compiler.Wam.ClauseCompiler? _assertClauseCompiler;

    /// <summary>The static program, linked once and reused across queries
    /// (ADR-015 chunk B). Null until the first query builds it; nulled
    /// whenever the static program changes (<see cref="ConsultString"/> /
    /// bundle load). A query links only its transient region against this.</summary>
    internal Shumway.Compiler.Wam.Linker.LinkResult? _staticLink;

    // Static-region layout order, so a consult does not move code that did
    // not change. The linker lays predicates out in list order, and the list
    // was "whatever the module compiler produced, then the precompiled
    // prelude appended" — so consulting one fact pushed the whole prelude
    // down by its size, and every address baked against the old layout
    // (Tier-1 wasm modules bake deopt pcs, resume markers and BP encodings;
    // debug metadata and any host-held address likewise) pointed into
    // different code. The layout is now append-only: a predicate keeps the
    // ordinal it was first laid out with, and anything new or changed takes
    // a fresh ordinal at the end. Unchanged predicates therefore keep their
    // addresses across consults, which is what the other backends already
    // assume.
    private readonly Dictionary<int, (int Ordinal, ulong Hash,
        Shumway.Compiler.Wam.CompiledPredicate Pred)> _staticLayout = new();
    private int _staticLayoutNext;

    // Superseded versions, by the ordinal they still occupy. A reconsult
    // replaces a predicate: the new version is appended, and the old one
    // stays exactly where it was — dead, owning nothing — so the code laid
    // out after it keeps its address. Reclaiming the space is future work
    // (see StaticDeadRegions), which is why the inventory is kept.
    private readonly SortedDictionary<int, Shumway.Compiler.Wam.CompiledPredicate>
        _staticDead = new();

    /// <summary>Indices into the ordered static list that are laid out but
    /// own nothing — handed to the linker each time the region is built.</summary>
    internal HashSet<int>? StaticDeadIndices { get; private set; }

    /// <summary>Where the dead regions of the current static program are,
    /// and how big: (address, size, the functor whose old version it was).
    /// The bookkeeping a future pass needs to reuse the holes a reconsult
    /// leaves; nothing reuses them yet, so this only ever grows within an
    /// engine's life and is rebuilt from scratch by a full relink.</summary>
    public IReadOnlyList<Shumway.Compiler.Wam.Linker.DeadRegion> StaticDeadRegions
        => _staticLink?.DeadRegions
           ?? (IReadOnlyList<Shumway.Compiler.Wam.Linker.DeadRegion>)
              System.Array.Empty<Shumway.Compiler.Wam.Linker.DeadRegion>();

    private static ulong LayoutHash(Shumway.Compiler.Wam.CompiledPredicate p)
    {
        const ulong prime = 1099511628211UL;
        ulong h = 14695981039346656037UL;
        foreach (byte b in p.Bytecode) { h ^= b; h *= prime; }
        h ^= (uint)p.Bytecode.Length; h *= prime;
        // Switch tables and call sites live outside the bytecode but decide
        // what the linker writes into it.
        foreach (var t in p.SwitchTables)
        {
            h ^= (uint)t.DefaultAddress; h *= prime;
            h ^= (uint)t.MissAddress; h *= prime;
            for (int i = 0; i < t.Count; i++)
            { h ^= (uint)t.Keys[i]; h *= prime; h ^= (uint)t.Values[i]; h *= prime; }
        }
        foreach (var c in p.CallSites)
        {
            h ^= (uint)c.OpcodeOffset; h *= prime;
            h ^= (uint)c.CalleeFunctorId; h *= prime;
        }
        return h;
    }

    /// <summary>Sorts the static region into its stable layout order (see
    /// <see cref="_staticLayout"/>). In-place and stable, so predicates
    /// sharing an ordinal keep their relative order.</summary>
    internal void OrderStaticRegion(
        List<Shumway.Compiler.Wam.CompiledPredicate> preds)
    {
        // The sets, as the layout sees them: A = what is being laid out now,
        // B = what the layout already holds. B minus A keeps its ordinal and
        // therefore its address. A minus B is appended. A intersect B splits:
        // unchanged keeps its ordinal, changed leaves its old version behind
        // as a dead region and the new one is appended like a fresh
        // predicate.
        var keyed = new List<(int Key, Shumway.Compiler.Wam.CompiledPredicate P,
                              bool Dead)>(preds.Count + _staticDead.Count);
        var live = new HashSet<int>();
        for (int i = 0; i < preds.Count; i++)
        {
            var pred = preds[i];
            live.Add(pred.FunctorId);
            ulong hash = LayoutHash(pred);
            if (_staticLayout.TryGetValue(pred.FunctorId, out var at))
            {
                if (at.Hash == hash)
                {
                    keyed.Add((at.Ordinal, pred, false));
                    continue;
                }
                // Changed: its old version stays where it was, dead.
                _staticDead[at.Ordinal] = at.Pred;
            }
            int ordinal = _staticLayoutNext++;
            _staticLayout[pred.FunctorId] = (ordinal, hash, pred);
            keyed.Add((ordinal, pred, false));
        }
        // The dead versions occupy their old ordinals. One whose functor is
        // absent from this layout entirely (abolished, or a reconsult that
        // dropped it) stays dead too — the space is still spoken for.
        foreach (var (ordinal, dead) in _staticDead)
            keyed.Add((ordinal, dead, true));

        keyed.Sort((a, b) => a.Key.CompareTo(b.Key));
        preds.Clear();
        HashSet<int>? deadIndices = null;
        for (int i = 0; i < keyed.Count; i++)
        {
            preds.Add(keyed[i].P);
            if (keyed[i].Dead) (deadIndices ??= new()).Add(i);
        }
        StaticDeadIndices = deadIndices;
    }

    /// <summary>The persistent program buffer: <c>prefix + static + dynamic</c>,
    /// then each query's own code and whatever the query appends (asserted
    /// clauses, consulted files). Owned by PrologEngine across queries and
    /// grown in place up to <see cref="CodeSpaceLimit"/>; a query's
    /// <see cref="Activation.CurrentProgram"/> is this array. Null until the
    /// first query builds it; nulled by <see cref="InvalidatePersistent"/>
    /// when the dynamic-functor set changes (consult, declaration).</summary>
    internal byte[]? _persistentProgram;

    /// <summary>Logical end of <see cref="_persistentProgram"/>. The
    /// buffer is over-allocated (capacity-doubled), so a slack tail
    /// of zero bytes (Invalid opcode) follows the valid region; a stray
    /// PC into it fails loudly.</summary>
    internal int _persistentLength
    {
        get => _persistentEnd.Length;
        set => _persistentEnd.Length = value;
    }

    // Shared with the activations on the buffer; another buffer, another object.
    internal CodeEnd _persistentEnd = new();

    /// <summary><see cref="_persistentLength"/> as the last link or adoption
    /// left it: the auto-compaction compares the buffer's growth since with
    /// it. Adopted code is linked code, not growth to reclaim.</summary>
    internal int _persistentLengthAtLink;

    /// <summary>The launcher prefix's length: the static region's sites are at
    /// this offset in the buffer.</summary>
    internal int _persistentPrefixLength;

    /// <summary>Cached link result for the dynamic predicates only —
    /// the address map a per-query link uses to resolve calls into
    /// the dynamic region without re-linking it.</summary>
    internal Shumway.Compiler.Wam.Linker.LinkResult? _dynamicLink;


    /// <summary>The most bytes the code buffer may hold: the persistent program,
    /// what queries add to it (asserted clauses, consulted files) and the running
    /// queries' own code. Growing past it is <c>resource_error(code_space)</c>.
    /// Addresses stay below the resume markers, so at most
    /// <see cref="Activation.ResumeMarkerBase"/> (1 GB); the default is that
    /// in a 64-bit process and 256 MB in a 32-bit one, whose heap cannot hold
    /// an array near the markers.</summary>
    public int CodeSpaceLimit
    {
        get => _codeSpaceLimit;
        set
        {
            if (value <= 0 || value > Activation.ResumeMarkerBase)
                throw new ArgumentOutOfRangeException(nameof(value),
                    $"CodeSpaceLimit must be in (0, {Activation.ResumeMarkerBase}].");
            _codeSpaceLimit = value;
        }
    }

    private int _codeSpaceLimit = DefaultCodeSpaceLimit;

    /// <summary>The most bytes one query may take for its terms, its stack and
    /// trails, and the solutions <c>findall/3</c> and its family are collecting;
    /// 0, the default, for no limit, else at least
    /// <see cref="MinQueryMemoryLimit"/>. A query that needs more raises
    /// <c>resource_error(memory)</c>, which it may catch, and the engine goes on
    /// working. It holds for the queries that start after it is set. The
    /// database, the global variables and what .NET code allocates are not the
    /// query's, and a query a foreign predicate runs has a limit of its own.</summary>
    public long QueryMemoryLimit
    {
        get => _queryMemoryLimit;
        set
        {
            if (value != 0 && value < MinQueryMemoryLimit)
                throw new ArgumentOutOfRangeException(nameof(value),
                    $"QueryMemoryLimit must be 0 (no limit) or at least {MinQueryMemoryLimit} bytes.");
            _queryMemoryLimit = value;
        }
    }

    private long _queryMemoryLimit;

    /// <summary>The least <see cref="QueryMemoryLimit"/> can be, 1 MB: a query
    /// starts with more than half of it.</summary>
    public const long MinQueryMemoryLimit = 1024 * 1024;

    /// <summary>What <see cref="CodeSpaceLimit"/> starts at: the resume markers
    /// in a 64-bit process, 256 MB in a 32-bit one.</summary>
    public static int DefaultCodeSpaceLimit
        => Environment.Is64BitProcess ? Activation.ResumeMarkerBase : 256 * 1024 * 1024;

    /// <summary>What an assert needs left before the limit: it checks before
    /// changing the database, so a clause it cannot place leaves nothing behind.
    /// A single clause's code is far smaller.</summary>
    internal const int AssertCodeHeadroom = 64 * 1024;

    /// <summary>Where code of <paramref name="size"/> bytes goes in the persistent
    /// buffer (a query's code, before it is linked for that address): the first
    /// hole it fits, so a loop of queries that each leave one does not move the
    /// end of the buffer, else the end.</summary>
    internal int ReservePersistent(int size)
    {
        int hole = DynamicCodePatcher.TryReuseFreeChunk(DynChains.FreeChunks, size);
        return hole >= 0 ? hole : _persistentLength;
    }

    /// <summary>Puts <paramref name="code"/> at <paramref name="at"/>, the address
    /// <see cref="ReservePersistent"/> gave for its size: into the hole, or at the
    /// end of the buffer, grown as <see cref="Activation.AppendCode"/> grows it,
    /// the breakpoint record moving with it. <c>resource_error(code_space)</c> at
    /// <see cref="CodeSpaceLimit"/>, or when the process cannot allocate the
    /// grown array.</summary>
    internal void PlacePersistent(byte[] code, int at)
    {
        if (at != _persistentLength)
        {
            Array.Copy(code, 0, _persistentProgram!, at, code.Length);
            return;
        }
        int start = _persistentLength;
        long needed = (long)start + code.Length;
        if (needed > CodeSpaceLimit)
            throw new PrologRuntimeException("resource_error", "code_space") { Origin = ErrorOrigin.Engine };
        byte[] program = _persistentProgram!;
        if (needed > program.Length)
        {
            byte[] grown;
            try
            {
                grown = new byte[(int)Math.Max(needed, Math.Min(program.Length * 2L, CodeSpaceLimit))];
            }
            catch (OutOfMemoryException)
            {
                throw new PrologRuntimeException("resource_error", "code_space") { Origin = ErrorOrigin.Engine };
            }
            Array.Copy(program, grown, start);
            MoveBreakpointRecord(program, grown, start);
            CallSitesMoved(program, grown);
            _persistentProgram = grown;
            _persistentEnd = new CodeEnd { Length = start };
        }
        Array.Copy(code, 0, _persistentProgram!, start, code.Length);
        _persistentLength = (int)needed;
    }

    /// <summary>Whether the buffer <paramref name="engine"/> runs on has a hole
    /// of at least <paramref name="bytes"/>: room for a clause when the end has
    /// none left.</summary>
    internal bool HasFreeCodeChunk(Activation engine, int bytes)
    {
        return GetChainTable(engine) is { } table && table.FreeChunks.HasHole(bytes);
    }

    /// <summary>The query <paramref name="engine"/> ran is over: its code goes.
    /// At the end of the buffer (nothing was appended after it) the buffer
    /// shrinks back to where the code began; otherwise its bytes are a hole
    /// the next clause or live link fills. Nothing while a debug session may
    /// hold breakpoints in it, or once the buffer was rebuilt under it.</summary>
    internal void ReleaseQueryCode(Activation engine)
    {
        if (engine.HostProgram is not LinkedProgram { QueryEnd: > 0 } linked) return;
        int start = linked.QueryStart, end = linked.QueryEnd;
        linked.QueryEnd = 0;
        var table = GetChainTable(engine);
        if (table is null || !table.Current || DebugSession is not null) return;
        if (end == _persistentLength) _persistentLength = start;
        else DynamicCodePatcher.FreeBytes(table.FreeChunks, start, end - start);
    }

    /// <summary>Times the persistent program was marked stale: each one is
    /// a full build and a link of the buffer at the next setup, and the tests
    /// that pin a mutation in place read it.</summary>
    internal long PersistentInvalidations;

    /// <summary>A goal whose own load makes the layout stale keeps the buffer
    /// it runs on, and the chain table with it: its mutations go on in place.
    /// Stale is the dynamic link dropped, which lays the program out again at
    /// the next setup, in a buffer of its own (ADR-015, amendment of
    /// 2026-12-06).</summary>
    private bool LoadingGoalKeepsBuffer
        => _liveConsultEngine is { } goal && _persistentProgram is not null && EngineOwnsHostBuffer(goal);

    /// <summary>Marks the persistent program as stale so the next query
    /// setup rebuilds it. Called on every consult and on every change
    /// to the dynamic-functor set.</summary>
    internal void InvalidatePersistent([System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        PersistentInvalidations++;
        if (LoadProfEnabled) ProfProductDrop("setup " + ProfSetupCalls + " persistent: " + caller);
        bool dropped = (_persistentProgram is null && _dynamicLink is null) || LoadingGoalKeepsBuffer;
        if (!LoadingGoalKeepsBuffer)
        {
            _persistentProgram = null;
            _persistentEnd = new CodeEnd();
        }
        _dynamicLink = null;
        if (_adoptedStatics.Count > 0) _staticRelinkPending = true;
        // every mutation that can change the per-module
        // transform derivation funnels through here (consult, bundle
        // load, abolish, restore_state, dynamic-functor-set changes);
        // advance the derivation generation so the static / dynamic
        // rewrite caches recompute at the next query setup, and the
        // runtime import map with them (a load that waits for the next
        // setup says itself when it changes an import table). The
        // persistent link-metadata caches need no explicit nulling:
        // they are rebuilt whenever the persistent buffer is
        // (builtPersistentNow), which this method forces.
        _derivationGen++;
        NoteImportsChanged();
        // chain state + free-list describe offsets in the
        // now-invalidated buffer; start a fresh table for the rebuild.
        // Live engines still running on the old buffer keep their own
        // table on their activation — invalidation never desyncs
        // an in-flight query's in-place dispatch. Dropped already: the fresh
        // table stands (each mutation of a query after the drop comes here).
        if (!dropped) ResetDynChains();
    }

    /// <summary>Marks the linked program stale and leaves the derivation as
    /// it is: for a change of what is linked that changes no clause a module
    /// was consulted with, no manifest and no set of dynamic functors. The
    /// next setup lays the program out and links it again, from the compiles
    /// it has: nothing is transformed again, and only a dynamic predicate
    /// that was mutated is compiled. <paramref name="statics"/> when the set
    /// of static predicates changed, which links the static region again
    /// too.</summary>
    internal void InvalidateLayout(bool statics,
        [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        PersistentInvalidations++;
        if (LoadProfEnabled) ProfProductDrop("setup " + ProfSetupCalls + " layout: " + caller);
        bool dropped = (_persistentProgram is null && _dynamicLink is null) || LoadingGoalKeepsBuffer;
        if (!LoadingGoalKeepsBuffer)
        {
            _persistentProgram = null;
            _persistentEnd = new CodeEnd();
        }
        _dynamicLink = null;
        // The product holds a mutated predicate's compile as it was, which a
        // link of the buffer must not use (DeferStaleDynamicPredicates).
        _programProduct = null;
        if (statics)
        {
            _staticLink = null;
            _skipCompileMergedCache = null;
        }
        // The adopted code goes with the buffer: the next link of the static
        // region has it, with the rest.
        else if (_adoptedStatics.Count > 0) _staticRelinkPending = true;
        if (!dropped) ResetDynChains();
    }

    // ---- a goal's load that leaves the program linked (ADR-015, amendment
    // of 2026-12-10, step 2) ----
    //
    // A load in a goal that owns the host's buffer marks nothing stale when it
    // starts: it links what it loads into that buffer, and the next setup
    // adopts the links of the goal's loads, all at once (one copy of the
    // address maps). A setup during a load, a load the adoption does not
    // cover, or any other mark of a stale program in between, and the program
    // is laid out again as after any load. Only a setup builds the links and
    // the product, and it settles the loads first: a dynamic link still in
    // place at the adoption means nothing marked the program stale since.

    /// <summary>The loads of a goal whose marks of a stale program wait for
    /// the next setup.</summary>
    internal sealed class DeferredLoads
    {
        public required Activation Engine { get; init; }
        // The consult depth of the load in progress, or 0 between loads.
        public int Depth;
        // The depths of the loads that one is inside of, outermost first.
        public List<int>? Outer;
        public bool Cancelled;
        public readonly List<LivePublish> Publishes = new();
        // The predicates the loads turned from static to dynamic: the entry
        // of the static code leads to the trampoline in the goal's buffer.
        // The name the store has it under, with its other name (the bare
        // one, or the module's own).
        public Dictionary<int, int>? TurnedDynamic;
        // The static predicates the loads withdrew, with their entries.
        public List<(int Entry, int Fid)>? Withdrawn;
    }

    /// <summary>A load of <paramref name="engine"/> withdrew the static
    /// predicate <paramref name="fid"/>, whose code is at <paramref name="entry"/>.</summary>
    internal void NoteWithdrawnByLoad(Activation engine, int entry, int fid)
    {
        if (_deferredLoads is { Cancelled: false } loads && loads.Depth != 0 && ReferenceEquals(loads.Engine, engine))
            (loads.Withdrawn ??= new()).Add((entry, fid));
    }

    /// <summary>The load at <paramref name="depth"/> left predicates of
    /// <paramref name="module"/> that had static clauses without them: those
    /// that are dynamic now.</summary>
    internal void NoteTurnedDynamic(int depth, string module, HashSet<int> bareFids)
    {
        if (_deferredLoads is not { Cancelled: false } loads || loads.Depth != depth) return;
        foreach (int bare in bareFids)
        {
            int own = MangleFunctor(module, bare);
            if (_dynStore.IsDynamic(own)) (loads.TurnedDynamic ??= new())[own] = bare;
            else if (_dynStore.IsDynamic(bare)) (loads.TurnedDynamic ??= new())[bare] = own;
        }
    }

    // What AdoptLoads kept of them, for the adoption of the goal's trampolines
    // at the same setup.
    private Dictionary<int, int>? _turnedDynamicAdopted;

    internal DeferredLoads? _deferredLoads;

    /// <summary>Loads whose link the host adopted, with no layout after. For tests.</summary>
    internal long LoadsAdopted;

    /// <summary>At the start of a load at <paramref name="depth"/>: whether
    /// its marks of a stale program can wait for the next setup. The goal owns
    /// the host's buffer, the program is linked, the loads in progress defer
    /// theirs, and no debug session keeps a record of the buffer.</summary>
    internal bool TryDeferLoad(int depth)
    {
        if (_liveConsultEngine is not { } goal) return false;
        if (_deferredLoads is { } loads)
        {
            if (loads.Cancelled || !ReferenceEquals(loads.Engine, goal)) return false;
            // A load inside a deferred one waits with it. One an exception
            // left stays in the list, and its depth is never 0 again.
            if (loads.Depth != 0) (loads.Outer ??= new()).Add(loads.Depth);
            loads.Depth = depth;
            return true;
        }
        if (!LinkedProgramAdopts(goal) || _staticRewriteModuleLocals is null) return false;
        _deferredLoads = new DeferredLoads { Engine = goal, Depth = depth };
        return true;
    }

    /// <summary>Whether the load at <paramref name="depth"/> defers its marks.
    /// Not between loads: what a goal changes outside a load marks the
    /// program stale.</summary>
    internal bool DefersLoad(int depth)
        => depth != 0 && _deferredLoads is { Cancelled: false } loads && loads.Depth == depth;

    /// <summary>The load at <paramref name="depth"/> ends. With
    /// <paramref name="adopt"/> its link waits for the next setup; otherwise
    /// the deferred marks are made now. Nothing when that load deferred none.</summary>
    internal void EndDeferredLoad(int depth, bool adopt)
    {
        if (_deferredLoads is not { } loads || loads.Depth != depth) return;
        loads.Depth = 0;
        if (loads.Outer is { Count: > 0 } outer)
        {
            loads.Depth = outer[outer.Count - 1];
            outer.RemoveAt(outer.Count - 1);
        }
        if (!adopt) CancelDeferredLoads();
    }

    /// <summary>The load at <paramref name="depth"/> ends having deferred
    /// nothing since <see cref="TryDeferLoad"/> opened its deferral: the
    /// deferral goes, and the next setup has nothing to adopt.</summary>
    internal void DropDeferredLoad(int depth)
    {
        if (_deferredLoads is { Cancelled: false } loads && loads.Depth == depth
            && loads.Outer is not { Count: > 0 } && loads.Publishes.Count == 0
            && loads.Withdrawn is null && loads.TurnedDynamic is null)
            _deferredLoads = null;
        else
            EndDeferredLoad(depth, adopt: true);
    }

    /// <summary>For a host that reads the linked program outside a query: the
    /// program is linked, and what the last loads brought is part of it. Only a
    /// query's setup does either.</summary>
    internal void LinkProgramNow()
    {
        if (_staticLink is null || _deferredLoads is not null) Query("true.");
    }

    // The deferred marks of a stale program, made.
    private void CancelDeferredLoads()
    {
        if (_deferredLoads is not { Cancelled: false } loads) return;
        loads.Cancelled = true;
        _staticLink = null;
        InvalidatePersistent();
    }

    /// <summary>At a setup: the links of a goal's loads become part of the
    /// program, or the program is laid out again. A load still in progress,
    /// or one an exception left, makes its marks now and defers no more: only
    /// a load whose end checked what it changed is adopted.</summary>
    private void SettleDeferredLoads()
    {
        if (_deferredLoads is not { } loads) return;
        if (loads.Depth != 0 || !AdoptLoads(loads)) CancelDeferredLoads();
        _deferredLoads = null;
    }

    // The derivation of the program goes stale: the next build of a product
    // transforms the changed modules again, and lays the program out (the
    // regeneration drops both links). Until then the product and the links
    // stay, with the loads' code adopted, and the locals the rewrite of a
    // query reads take the loads' heads.
    private bool AdoptLoads(DeferredLoads loads)
    {
        if (loads.Cancelled || !LinkedProgramAdopts(loads.Engine)
            || _staticRewriteModuleLocals is not { } moduleLocals)
            return false;
        // A module compiled against what a name meant before the loads (a
        // global it looked up, a public it qualified) is transformed again,
        // which only a layout does.
        if (!ModuleTransformsStillResolve()) return false;
        if (loads.Publishes.Count > 0 && !AdoptLiveLinks(loads.Engine, loads.Publishes, retargets: true))
            return false;
        // A predicate of the static region a load withdrew is no longer at
        // its entry for a tier that asks. One a goal's load put at the entry,
        // before or after it went, has not been compared with a cold engine.
        if (loads.Withdrawn is { } withdrawn)
        {
            foreach (var (entry, _) in withdrawn)
                if (_adoptedStatics.ContainsKey(entry) || _adoptedEntries.ContainsKey(entry)) return false;
            var byAddress = MapsInUse
                ? new Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>(_persistentPredsByAddressCache!)
                : _persistentPredsByAddressCache!;
            foreach (var (entry, _) in withdrawn) byAddress.Remove(entry);
            _persistentPredsByAddressCache = byAddress;
        }
        // The derivation kept has the source clauses of a predicate that is
        // no longer static, and a snapshot of the dynamic predicate of that
        // name starts with a module's source clauses for it.
        if (_staticRewriteHeadFids is { } heads)
        {
            HashSet<int>? left = null;
            void Leaves(int fid)
            {
                if (heads.Contains(fid)) (left ??= new HashSet<int>(heads)).Remove(fid);
            }
            if (loads.Withdrawn is not null)
                foreach (var (_, fid) in loads.Withdrawn) Leaves(fid);
            if (loads.TurnedDynamic is not null)
                foreach (int name in loads.TurnedDynamic.Keys) Leaves(name);
            if (left is not null) _staticRewriteHeadFids = left;
        }
        // New sets: a set's identity keys the rewrite of dynamic clauses.
        Dictionary<string, HashSet<int>>? updated = null;
        var done = new HashSet<string>();
        foreach (var published in loads.Publishes)
        {
            if (published.Module is not { } module || !done.Add(module)) continue;
            var locals = moduleLocals.TryGetValue(module, out var had) ? new HashSet<int>(had) : new HashSet<int>();
            locals.UnionWith(CurrentLocalsOf(module));
            (updated ??= new Dictionary<string, HashSet<int>>(moduleLocals))[module] = locals;
            if (module == DefaultModuleName) _staticRewriteUserLocals = locals;
        }
        if (updated is not null) _staticRewriteModuleLocals = updated;
        _derivationGen++;
        _programProduct!.DerivationGen = _derivationGen;
        _turnedDynamicAdopted = loads.TurnedDynamic;
        LoadsAdopted++;
        return true;
    }

    /// <summary>Whether every module's cached transform still resolves its
    /// names as when it was made: the checks a setup makes before it reuses
    /// one.</summary>
    private bool ModuleTransformsStillResolve()
    {
        foreach (var mte in _moduleTransformCache.Values)
            if (!QualifiedResolutionsStillValid(mte.QualifiedResolutions)
                || !MetaArgLookupsStillValid(mte.MetaArgLookups)
                || !GlobalLookupsStillValid(mte.GlobalLookups)
                || !UserImportLookupsStillValid(mte.UserImportLookups))
                return false;
        return true;
    }

    // ---- static code added to the linked program (ADR-015, amendment) ----
    //
    // The code of a module a running goal brought in is linked into the
    // host's buffer by that goal. Kept here, it is part of the program for
    // the queries that follow, with no link of the whole program: its
    // predicates by address, their addresses by functor, and its switch
    // tables at the slots its code names. All of it goes when the buffer is
    // laid out again, which links these predicates with the static region.
    internal readonly Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate> _adoptedStatics = new();
    internal readonly Dictionary<int, int> _adoptedAddresses = new();
    internal readonly List<(int Index, Shumway.Core.SwitchTable Table)> _adoptedTables = new();
    // An entry a load made a trampoline, and the version it leads to. Not in
    // _adoptedStatics: a tier compiles a predicate against the address of its
    // code, and the entry holds only the jump.
    internal readonly Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate> _adoptedEntries = new();

    // Ranges of the static region that no longer hold the code its link laid:
    // a version a load replaced, whose bytes are recycled, and an entry that
    // became a jump. A site the link lists inside one is not a call site any
    // more: a write there lands in other code (ADR-015, clause selection
    // amendment).
    private List<(int Start, int End)>? _staticCodeGone;

    internal void NoteStaticCodeGone(int start, int end)
    {
        if (_staticLink is null || start < _persistentPrefixLength
            || start >= _persistentPrefixLength + _staticLink.Bytecode.Length)
            return;
        (_staticCodeGone ??= new()).Add((start, end));
    }

    private bool StaticSiteGone(int site)
    {
        if (_staticCodeGone is not { } gone) return false;
        foreach (var (start, end) in gone)
            if (site >= start && site < end) return true;
        return false;
    }

    /// <summary>Advances when the static predicates of the linked program
    /// change: a link of the static region, and code adopted into the buffer.
    /// What a tier compares to know whether there is anything new.</summary>
    internal int StaticProgramVersion;

    /// <summary>Links of the whole program a module brought in did without.</summary>
    internal long AdoptedLinks;

    /// <summary>The static predicates of the linked program, by the address
    /// of their code: the static region's and the adopted ones, but a version
    /// a load replaced.</summary>
    internal IEnumerable<KeyValuePair<int, Shumway.Compiler.Wam.CompiledPredicate>> LinkedStatics()
    {
        if (_staticLink is not { } link) yield break;
        foreach (var kv in link.PredicatesByAddress)
            if (!_adoptedEntries.ContainsKey(kv.Key)) yield return kv;
        foreach (var kv in _adoptedStatics) yield return kv;
    }

    /// <summary>The first switch-table slot a query's own tables may take:
    /// past the static and the dynamic regions' and past every adopted one.</summary>
    private int QueryTableBase(int persistentTables)
    {
        int at = persistentTables;
        foreach (var (index, _) in _adoptedTables)
            if (index >= at) at = index + 1;
        return at;
    }

    /// <summary>ADR-041, clause selection amendment: the first slot a dynamic
    /// predicate's snapshot index may put its tables in, for an activation
    /// whose list holds <paramref name="listCount"/>: past them and past every
    /// adopted one, so the slots are the same in every query after.</summary>
    internal int SnapshotTableBase(int listCount) => QueryTableBase(listCount);

    // The slots retired snapshot indexes left, as runs: no table of the
    // program nor an adopted one is there, in this query or in a later one.
    private readonly List<(int Start, int Count)> _freeSnapshotTables = new();

    internal void FreeSnapshotTables(int start, int count)
    {
        if (count > 0) _freeSnapshotTables.Add((start, count));
    }

    /// <summary>The first slot of a free run of <paramref name="count"/>
    /// among those retired snapshot indexes left, which it takes; -1 when
    /// there is none. A run something else took since (a link made while
    /// the goal runs looks for empty slots too) is dropped.</summary>
    internal int TakeFreeSnapshotTables(int count, List<Shumway.Core.SwitchTable> tables)
    {
        if (count <= 0) return -1;
        for (int i = 0; i < _freeSnapshotTables.Count; i++)
        {
            var (start, free) = _freeSnapshotTables[i];
            if (!StillFree(start, free))
            {
                _freeSnapshotTables.RemoveAt(i--);
                continue;
            }
            if (free < count) continue;
            if (free == count) _freeSnapshotTables.RemoveAt(i);
            else _freeSnapshotTables[i] = (start + count, free - count);
            return start;
        }
        return -1;

        bool StillFree(int start, int free)
        {
            for (int at = start; at < start + free && at < tables.Count; at++)
                if (tables[at] is not null) return false;
            foreach (var (index, _) in _adoptedTables)
                if (index >= start && index < start + free) return false;
            return true;
        }
    }

    /// <summary>A debug session keeps a record per buffer of what is in it, and
    /// debug code is stepped clause by clause: no snapshot index then.</summary>
    internal bool DynamicSnapshotsBlocked
        => _debugEvalDepth > 0 || DebugSession is not null || _flags.EmitDebugInfo || _flags.DebugCodegen;

    /// <summary>Whether code <paramref name="engine"/> links into the host's
    /// buffer can become part of the linked program: the engine owns the
    /// buffer, the program is linked, and no debug session keeps a record of
    /// what is linked in the buffer.</summary>
    private bool LinkedProgramAdopts(Activation engine)
        => _persistentProgram is not null && _staticLink is not null && _dynamicLink is not null
           && _programProduct is not null && _persistentAddressesCache is not null
           && _persistentAddressBaseCache is not null && _persistentPredsByAddressCache is not null
           && EngineOwnsHostBuffer(engine) && !DynamicSnapshotsBlocked;

    /// <summary>Makes what <paramref name="engine"/> just linked into the
    /// host's buffer part of the linked program. False, and nothing changed,
    /// when it cannot be: the caller lays the program out again.</summary>
    internal bool AdoptLiveLink(Activation engine, LivePublish published)
        => AdoptLiveLinks(engine, new[] { published });

    /// <summary>The same for several links at once, with at most one copy of the maps.
    /// With <paramref name="retargets"/>, a link may have put a new version
    /// behind the entry of a predicate the program had: the entry names it.</summary>
    internal bool AdoptLiveLinks(Activation engine, IReadOnlyList<LivePublish> publishes, bool retargets = false)
    {
        if (!LinkedProgramAdopts(engine)) return false;
        foreach (var published in publishes)
            if (!ReferenceEquals(published.Engine, engine) || (published.Retargeted is not null && !retargets))
                return false;

        // An activation on this buffer reads the maps in use, and has neither
        // these tables in its list nor a reason to see a predicate appear
        // under it: it keeps them and the host takes new ones. With none on
        // the buffer the maps in use take the entries.
        bool inUse = MapsInUse;
        var addresses = inUse ? new Dictionary<int, int>(_persistentAddressesCache!) : _persistentAddressesCache!;
        var baseMap = inUse ? new Dictionary<int, int>(_persistentAddressBaseCache!) : _persistentAddressBaseCache!;
        var aliasBase = _persistentAliasBaseCache is null ? new Dictionary<int, int>()
            : inUse ? new Dictionary<int, int>(_persistentAliasBaseCache) : _persistentAliasBaseCache;
        var byAddress = inUse
            ? new Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>(_persistentPredsByAddressCache!)
            : _persistentPredsByAddressCache!;
        if (inUse) AdoptionMapCopies++;
        var entries = publishes.Count == 1 ? publishes[0].Entries : new Dictionary<int, int>();
        foreach (var published in publishes)
        {
            foreach (var (fid, at) in published.Entries)
            {
                addresses[fid] = at;
                baseMap[fid] = at;
                _adoptedAddresses[fid] = at;
                if (publishes.Count > 1) entries[fid] = at;
            }
            AddBareLocalAliases(baseMap, aliasBase, published.Entries);
            // Before this link's own predicates: one of them may lie where a
            // version an earlier link replaced was.
            if (published.Replaced is { } gone)
                foreach (int at in gone)
                {
                    byAddress.Remove(at);
                    _adoptedStatics.Remove(at);
                }
            foreach (var (at, pred) in published.Link.PredicatesByAddress)
            {
                byAddress[at] = pred;
                _adoptedStatics[at] = pred;
            }
            // A trampoline's address names the version it leads to, as in the
            // goal's own map (PublishLiveLink).
            if (published.Retargeted is { } behindEntries)
                foreach (var (entry, pred) in behindEntries)
                {
                    byAddress[entry] = pred;
                    _adoptedStatics.Remove(entry);
                    _adoptedEntries[entry] = pred;
                }
            for (int i = 0; i < published.Link.SwitchTables.Count; i++)
                _adoptedTables.Add((published.TableBase + i, published.Link.SwitchTables[i]));
        }
        _persistentAddressesCache = addresses;
        _persistentAddressBaseCache = baseMap;
        _persistentAliasBaseCache = aliasBase;
        _persistentPredsByAddressCache = byAddress;

        // The static region's calls to these predicates were linked before
        // there was anything to call: they name them now, as a link of the
        // region would have them.
        var aliases = BareLibraryAliases();
        byte[] program = _persistentProgram!;
        foreach (var (offset, callee) in _staticLink!.UnresolvedSites)
        {
            if (!entries.TryGetValue(callee, out int target)
                && !(aliases is not null && aliases.TryGetValue(callee, out int named)
                     && entries.TryGetValue(named, out target)))
                continue;
            if (StaticSiteGone(_persistentPrefixLength + offset)) continue;
            Shumway.Core.BytecodeIO.WriteInt32(program, _persistentPrefixLength + offset + 1, target);
        }
        StaticProgramVersion++;
        AdoptedLinks += publishes.Count;
        _persistentLengthAtLink = _persistentLength;
        return true;
    }

    /// <summary>Copies of the address maps made to adopt links. For tests.</summary>
    internal long AdoptionMapCopies;

    /// <summary>Whether an activation runs on the host's buffer: each one
    /// reads the host's address maps under its own, by reference.</summary>
    private bool MapsInUse => DynChains.Attached > 0;

    /// <summary>What a live link published, for <see cref="AdoptLiveLink"/>:
    /// the link, where its switch tables went, and each predicate's entry.</summary>
    internal sealed record LivePublish(Activation Engine, Shumway.Compiler.Wam.Linker.LinkResult Link,
        int TableBase, Dictionary<int, int> Entries,
        Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? Retargeted, List<int>? Replaced, string? Module);

    internal LivePublish? _lastLivePublish;
    internal bool _captureLivePublish;

    /// <summary>Set by a change of tier, which changes the form of a call to
    /// a static predicate: the next setup links the static region again.
    /// Not at once, as <see cref="InvalidateLayout"/> does for new code: the
    /// tiers read the link they are installed against until then, and the
    /// change can come in the middle of a setup.</summary>
    internal bool _staticRelinkPending;

    /// <summary>user-facing entry point for
    /// persistent-buffer compaction. Invalidates the cached dynamic-
    /// region link so the next query setup rebuilds it from current
    /// <c>_dynamicClauses</c>. After a long run of in-place
    /// mutations, the buffer accumulates clause
    /// bodies and chain entries that aren't reachable from any
    /// current clause; compaction reclaims them by starting the
    /// next dynamic region's layout from scratch. Reachable
    /// addresses captured by in-flight choice points stay valid
    /// only until the next query setup runs, so callers should
    /// invoke compaction between top-level queries — not inside a
    /// running query.</summary>
    internal void CompactDynamicCodeBuffer()
    {
        InvalidatePersistent();
        _persistentMutationsSinceCompact = 0;
    }

    /// <summary>mutation counter that drives
    /// the auto-compaction watermark. Bumped on every dynamic-store
    /// mutation (assertz / asserta / retract / abolish); reset by
    /// <see cref="CompactDynamicCodeBuffer"/> and by the auto-
    /// compaction trigger in <c>SetupQueryFromTerm</c>.</summary>
    private long _persistentMutationsSinceCompact;

    /// <summary>How many dynamic-store mutations the engine accumulates
    /// between checks of the persistent buffer's growth, at a query's setup:
    /// the buffer is compacted once it has grown to twice its length at the
    /// last link or adoption. Default 1000; <c>long.MaxValue</c> disables the checks.
    /// Compaction itself stays callable via <c>compact_dynamic_buffer/0,1</c>.</summary>
    public long CompactWatermark { get; set; } =
        long.TryParse(Environment.GetEnvironmentVariable("SHUMWAY_COMPACT_WATERMARK"), out long w) ? w : 1000;

    /// <summary>diagnostic read of the mutation
    /// counter (mainly for tests that need to verify auto-compaction
    /// fires at the right moment).</summary>
    public long PersistentMutationsSinceCompact =>
        _persistentMutationsSinceCompact;

    /// <summary>ADR-077: the engine's tables.</summary>
    internal TableSpace Tables { get; } = new();

    /// <summary>Drops the cached compiled predicate for
    /// <paramref name="functorId"/>. Called by every mutation path
    /// (<see cref="Assertz"/>, <see cref="Asserta"/>,
    /// <see cref="RemoveDynamic"/>, <see cref="RemoveDynamicByReference"/>,
    /// <see cref="AbolishDynamic"/>) so the next query sees a fresh
    /// compile that picks up the modification.</summary>
    internal void InvalidateDynamicCache(int functorId, bool load = false)
    {
        // Every dynamic-store mutation funnels through here (assertz,
        // asserta, retract, abolish), so this is the one place the
        // ADR-015 generation clock has to advance and the
        // auto-compaction mutation counter ticks.
        _dbGeneration.Value++;
        if (Tables.Watching) Tables.DynamicChanged(functorId);
        _persistentMutationsSinceCompact++;
        _snapshotStaleFids.Add(functorId);
        _snapshotWaitsForBuild.Remove(functorId);
        // The persistent buffer holds the mutation (ADR-015): the next setup
        // keeps the program product for a predicate of facts.
        DropDynamicCompiled(functorId);
        _productStaleDynamicFids.Add(functorId);
        // ADR-023 — the predicate changed, so any cached Tier-1 IL snapshot of it
        // is stale: evict it, and clear every live query interpreter's direct
        // fid-table slot so the very next dispatch re-resolves live (falling
        // back to the Tier-0 enter_dynamic chain — the logical update view).
        // All live interps, not just the current one: a suspended outer
        // activation resumes with its own table, and a stale slot there
        // dispatched an evicted dynamic snapshot (the Logtalk-under-promotion
        // silent failure). Under a load, a resume into the snapshot continues
        // on Tier-0 (ADR-049, point 17).
        InvalidateIlForFunctor(functorId, load);
        // ADR-015, amendment of 2026-12-07: under arity_compat the calls in
        // code that holds the clauses they began with go on in the chain.
        if (_flags.ArityCompat) MoveCallsToChain(functorId);
        // ADR-034 — and any caller whose IL embeds this predicate's inlined
        // snapshot must stop using it: the emitted clause-entry staleness test
        // reads this host-lifetime set (shared into every per-query engine),
        // so the fallback path takes over from the very next clause entry.
        _mutatedDynamicFids.Add(functorId);
        // An asserted/retracted expansion hook changes what the discriminator
        // index may skip.
        if (IsGlobalHookFunctor(functorId)) _hookIndexValid = false;
        // the functor's clause list changed, so its cached
        // transformed/rewritten clauses are stale too.
        _dynamicRewriteCache.Remove(functorId);
    }

    // ADR-015, amendment of 2026-12-07: for each open activation under
    // arity_compat, from the floor of the predicate's held calls up. A wasm
    // module enters another with no entry the floor sees: the calls of a
    // snapshot's module are looked for over the whole stack.
    private void MoveCallsToChain(int functorId)
    {
        _heldFloors.TryGetValue(functorId, out var floor);
        bool wasm = IlPromotion.Wasm?.HoldsShadow(functorId) == true;
        if (!wasm && (floor is null || floor.Value == int.MaxValue)) return;
        List<Tier1Artifact>? code = null;
        bool looked = false;
        int lowest = int.MaxValue;
        foreach (var engine in ChainPatcher.LiveActivations())
        {
            if (!engine.ImmediateView) continue;
            if (!looked)
            {
                code = IlPromotion.SnapshotCodeOf(functorId);
                looked = true;
            }
            ChainPatcher.MoveCallsToChain(engine, functorId, code, wasm ? 0 : floor!.Value, ref lowest);
        }
        if (looked && floor is not null) floor.Value = lowest;
    }

    // ADR-015: the snapshot of a dynamic predicate indexes every argument,
    // and under arity_compat the first alone. When the flag changes, what
    // was compiled for the other value leaves new calls, as after a change
    // to the predicate. The index of ADR-041 is checked where it is used.
    private void DropCodeOverDynamicClauses()
    {
        foreach (int fid in _dynStore.Functors.ToArray()) InvalidateIlForFunctor(fid);
    }

    private readonly Dictionary<int, HeldFloor> _heldFloors = new();

    internal HeldFloor HeldFloorOf(int functorId)
    {
        if (!_heldFloors.TryGetValue(functorId, out var floor))
            _heldFloors[functorId] = floor = new HeldFloor();
        return floor;
    }

    /// <summary>Drops a functor's promoted Tier-1 IL delegate and clears every
    /// live interpreter's direct-dispatch slot for it. For a static predicate
    /// whose clause set changed at consult time — the global expansion hooks
    /// (term_expansion/goal_expansion) are the sanctioned case: each library
    /// consult appends its hook clauses to the same global predicate. A hook
    /// promoted mid-consult (dcgs's ~50 clauses cross the call threshold) kept
    /// serving the pre-append IL, silently hiding every later library's hook
    /// clause (atts' `:- attribute` never fired). Dynamic mutations get this
    /// via <see cref="InvalidateDynamicCache"/>; consult-time static commits
    /// call it directly.</summary>
    internal void InvalidateIlForFunctor(int functorId, bool load = false)
    {
        // A load: a resume into the code continues on Tier-0 (ADR-049, point 13).
        if (load) IlPromotion.EvictForLoad(functorId);
        else IlPromotion.EvictDelegate(functorId);
        // ADR-054: a wasm snapshot of it leaves new calls too.
        IlPromotion.Wasm?.OnMutated(functorId);
        ClearLiveIlSlots(functorId);
    }

    /// <summary>A load in the query <paramref name="engine"/> runs linked
    /// what it did to <paramref name="functorIds"/> into that query's code
    /// (ADR-015, amendment 2026-12-03): the query's view of the program, which
    /// promotions compile from, is taken again.</summary>
    internal void NoteViewRelinked(Activation engine, HashSet<int> functorIds)
    {
        for (int i = _liveInterps.Count - 1; i >= 0; i--)
        {
            if (!_liveInterps[i].TryGetTarget(out var li))
            {
                _liveInterps.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(li.Activation, engine) && li.Tier1Dispatcher is Tier1DispatcherAdapter adapter)
                adapter.Relinked(functorIds);
        }
    }

    /// <summary>Clears every live interpreter's direct-dispatch slot for a
    /// functor whose delegate went: a running query's next call takes its
    /// bytecode, or whatever compiled code it has by then.</summary>
    private void ClearLiveIlSlots(int functorId)
    {
        for (int i = _liveInterps.Count - 1; i >= 0; i--)
        {
            if (!_liveInterps[i].TryGetTarget(out var li))
            {
                _liveInterps.RemoveAt(i);
                continue;
            }
            var ilTable = li.IlByFunctorId;
            if (ilTable is not null && (uint)functorId < (uint)ilTable.Length)
                ilTable[functorId] = null;
            li.Activation.EvictCps(functorId);   // ADR-061
        }
    }

    /// <summary>removes a dynamic predicate's compiled-bytecode
    /// cache entry and keeps the merged skip-compile cache in step, falling
    /// back to the static / precompiled tier's entry when one exists (the
    /// same precedence the merge uses: precompiled &lt; static &lt;
    /// dynamic). Used by <see cref="InvalidateDynamicCache"/>.</summary>
    internal void DropDynamicPredicateCacheEntry(int functorId)
    {
        // The compiled program product embeds this functor's compile.
        _programStamp++;
        DropDynamicCompiled(functorId);
    }

    /// <summary>Dynamic predicates mutated since the last query setup. The
    /// persistent buffer already holds the mutation (ADR-015), so the next
    /// setup keeps the product when each is a predicate of facts
    /// (<see cref="DeferStaleDynamicPredicates"/>): rebuilding the whole
    /// product after every assert cost O(program) per query.</summary>
    private readonly HashSet<int> _productStaleDynamicFids = new();

    /// <summary>Dynamic predicates the query setups compiled: one that kept
    /// its compile from an earlier setup is not counted.</summary>
    internal long DynamicPredicateCompiles;

    // A cached compile outlives the buffer it was linked into: across a
    // change of derivation for a predicate of facts, across a new layout for
    // every one. Linked code holds the literals and the transient atoms it
    // names (ADR-003); code that is only in the cache has to hold them
    // itself, or a sweep between the old buffer and the next link frees a
    // literal, and a collection gives an atom's id to another atom.
    private readonly Dictionary<int, (Shumway.Compiler.Wam.CompiledPredicate Pred, bool Literals, bool Atoms)>
        _dynamicCacheHeld = new();

    internal void CacheDynamicCompile(int functorId, Shumway.Compiler.Wam.CompiledPredicate pred)
    {
        ReleaseDynamicCompile(functorId);
        _dynamicPredicateCache[functorId] = pred;
        bool literals = ReferenceEquals(pred.PoolsRef, _literalPools);
        if (literals) _literalPools.AddRefs(pred.Bytecode);
        int[] atoms = Shumway.Compiler.Wam.CodeAtoms.Of(pred).Ids;
        bool held = atoms.Length > 0 && HostAtoms is not null;
        if (held) RetainCode(atoms);
        if (literals || held) _dynamicCacheHeld[functorId] = (pred, literals, held);
    }

    private void ReleaseDynamicCompile(int functorId)
    {
        if (!_dynamicCacheHeld.Remove(functorId, out var held)) return;
        if (held.Literals) _literalPools.Release(held.Pred.Bytecode);
        if (held.Atoms) DropCode(Shumway.Compiler.Wam.CodeAtoms.Of(held.Pred).Ids);
    }

    internal void UncacheDynamicCompile(int functorId)
    {
        ReleaseDynamicCompile(functorId);
        _dynamicPredicateCache.Remove(functorId);
    }

    internal void ClearDynamicCompiles()
    {
        foreach (int fid in new List<int>(_dynamicCacheHeld.Keys)) ReleaseDynamicCompile(fid);
        _dynamicPredicateCache.Clear();
    }

    private void DropDynamicCompiled(int functorId)
    {
        UncacheDynamicCompile(functorId);
        var merged = _skipCompileMergedCache;
        if (merged is null) return;
        if (_staticPredicateCache.TryGetValue(functorId, out var stat))
            merged[functorId] = stat;
        else if (_precompiledClauseCache.TryGetValue(functorId, out var pre))
            merged[functorId] = pre;
        else
            merged.Remove(functorId);
    }


    /// <summary>Per-engine cache of precompiled predicates from any
    /// bundle blob loaded with <see cref="LoadBundle(Bundle)"/>
    ///. The query-setup path consults this cache before
    /// running ModuleCompiler over the consulted source — for any
    /// predicate whose functor id is in the cache, the cached
    /// <see cref="Shumway.Compiler.Wam.CompiledPredicate"/> is reused
    /// verbatim. Mutating the cache directly is not supported; use
    /// <see cref="LoadBundle(Bundle)"/> to populate it.</summary>
    public IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> PrecompiledClauseCache
        => _precompiledClauseCache;
    internal readonly Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate> _precompiledClauseCache = new();

    /// <summary>pre-compiled predicates from source-less
    /// bundle entries. Their bytecode is already mangled + runtime-
    /// ready (ShmoCompiler in applies the same transforms
    /// SetupQueryFromTerm would), so they bypass the AST → ModuleCompiler
    /// pipeline entirely and slot straight into the static-link region.
    /// Populated by <see cref="LoadEntryFromBytecode"/> on
    /// <see cref="LoadBundle(Bundle)"/>; consumed by
    /// <see cref="SetupQueryFromTerm"/> when it (re)builds the static
    /// link. Keyed by FunctorId so a later source-carrying consult of
    /// the same predicate replaces the precompiled entry cleanly.</summary>
    internal readonly Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>
        _precompiledStaticPredicates = new();

    /// <summary>Persisted WAM-independent dispatch graphs (--strip-wam), keyed by
    /// runtime functor id, decoded at LoadBundle. Each query's activation gets a
    /// reference and takes a graph on its first dispatch through it, so a
    /// stripped indexed predicate resolves its entry clause without a WAM body.</summary>
    internal readonly Shumway.Compiler.Il.PersistedIndexGraphs _persistedIndexGraphs = new();

    /// <summary>Module names already warned about unbindable persisted IL, so
    /// the two load passes that visit an entry warn once, not twice.</summary>
    internal readonly HashSet<string> _warnedIlUnbindable = new();

    /// <summary>region member-entry aliases, keyed by the member's runtime
    /// functor id; the value is <c>EncodeResumeMarker(regionRootRuntimeFid, entryCursor)</c>.
    /// Populated at LoadBundle from each region method's <see cref="Shumway.Compiler.Il.
    /// IlPersistedEntry.RegionMembers"/> table. Injected into the query address map
    /// (lowest priority — only for a member with no WAM address and no standalone IL
    /// delegate) so a by-fid call to a stripped absorbed member dispatches into its
    /// region method at the member's entry cursor.</summary>
    internal readonly Dictionary<int, int> _regionMemberAliases = new();

    /// <summary>True when a call to <paramref name="fid"/> dispatches through
    /// Tier-1 IL: it has its own promoted delegate, or a persisted-IL region
    /// method covers it as an absorbed member (region alias). Region members
    /// have no standalone delegate by design, so
    /// <see cref="IlPromotionStore.IsPromoted"/> alone understates Tier-1
    /// coverage of a region-compiled bundle.</summary>
    internal bool IsTier1Dispatched(int fid) =>
        IlPromotion.IsPromoted(fid) || _regionMemberAliases.ContainsKey(fid);

    /// <summary>Eagerly compiles every compilable static predicate to
    /// Tier-1 IL now — the opt-in counterpart to the lazy default, for a program
    /// that will do enough queries to want the whole set hot before the first
    /// (a server warming up before it serves). Returns the number newly promoted.
    /// No-op when Tier-1 is disabled (Threshold ≤ 0 — the dispatch would keep
    /// call sites on bytecode, so a delegate would never run) or under Native AOT
    /// (no runtime codegen). Predicates already bound (persisted IL / prior
    /// promotion), region members (covered by their region method), and
    /// unpromotable shapes (dynamics, oversized) are skipped inside Warm.</summary>
    public int WarmAllCompilable()
    {
        int before = IlPromotion.PromotedCount;
        // A bundle's own compiled code needs no tier to be on.
        IlPromotion.PromoteOffers();
        if (IlPromotion.Threshold <= 0) return IlPromotion.PromotedCount - before;
        // Every predicate the engine has already compiled to WAM: each loaded
        // bundle module's decoded predicates (source-stripped and the bytecode
        // blob of a source-carrying entry), plus the consulted-source static
        // cache. A freshly consulted source that has not run a query yet has no
        // compiled predicates to warm — those promote lazily on first use.
        foreach (var module in _precompiledModules.Values)
            foreach (var pred in module.Predicates)
            {
                // The prelude's predicate as it is linked now, under its own
                // name when an arity program took the bare one (ADR-059).
                var linked = _preludeRelinked.TryGetValue(pred, out var relinked) ? relinked : pred;
                if (!_regionMemberAliases.ContainsKey(linked.FunctorId))
                    IlPromotion.Warm(linked.FunctorId, linked);
            }
        foreach (var (fid, pred) in StaticPredicateCache)
            if (!_regionMemberAliases.ContainsKey(fid))
                IlPromotion.Warm(fid, pred);
        return IlPromotion.PromotedCount - before;
    }

    /// <summary>read-only view of
    /// <see cref="_precompiledStaticPredicates"/>. Lets
    /// <see cref="BundleWriter.CompileEntryToIl"/> see the predicates
    /// loaded from a source-less bundle entry (the path),
    /// not just the ones populated by ConsultString.</summary>
    public IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate>
        PrecompiledStaticPredicates => _precompiledStaticPredicates;

    /// <summary>The module of each predicate a bundle entry loaded from its
    /// compiled code: what a bake of one wasm module per entry groups them
    /// by.</summary>
    public IEnumerable<(string Module, int FunctorId)> PrecompiledPredicateModules()
    {
        foreach (var (module, compiled) in _precompiledModules)
            foreach (var pred in compiled.Predicates)
                yield return (module, pred.FunctorId);
    }

    /// <summary>Per-engine cache of compiled dynamic predicates.
    /// The query-setup path consults this cache alongside
    /// <see cref="_precompiledClauseCache"/> so the ModuleCompiler can
    /// skip recompiling a dynamic predicate's bytecode + switch tables
    /// when its clause set hasn't changed since the last compile.
    /// Invalidated on every <c>assertz</c> / <c>asserta</c> /
    /// <c>retract</c> / <c>abolish</c> against the same functor.
    /// Predicates whose bytecode references per-module literal pools
    /// (string / float / big-integer) are filtered out at populate time
    /// — see <see cref="Shumway.Compiler.Wam.ModuleCompiler.IsCachedPredicateReusable"/>.</summary>
    public IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> DynamicPredicateCache
        => _dynamicPredicateCache;
    internal readonly Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate> _dynamicPredicateCache = new();

    /// <summary>Per-engine cache of compiled <em>static</em> predicates
    ///. Static predicates are immutable between consults, so
    /// once compiled their bytecode is reused on every subsequent query
    /// instead of being recompiled from source — which is the dominant
    /// cost a meta-call (findall / call / forall, each a fresh query
    /// setup) used to pay. Cleared wholesale by <see cref="ConsultString"/>,
    /// the only operation that changes the static program. Predicates
    /// whose bytecode references per-module literal pools are filtered
    /// out at populate time, exactly as for the dynamic cache.</summary>
    public IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> StaticPredicateCache
        => _staticPredicateCache;
    internal readonly Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate> _staticPredicateCache = new();

    // ====================================================================
    // per-query setup caching. Query setup used to re-derive
    // stable state on every query: the full transform chain over every
    // consulted module (prelude included), three dictionary merges, and a
    // bare-alias loop doing two Substring allocs + an intern per linked
    // functor. Everything below is a cache of one of those derivations,
    // keyed either by the derivation generation or by the persistent-link
    // rebuild.
    // ====================================================================

    /// <summary>derivation generation. Bumped by every mutation
    /// that can change the per-module transform pipeline's output: consult,
    /// bundle load, abolish, restore_state and every dynamic-functor-set
    /// change funnel through <see cref="InvalidatePersistent"/> (which
    /// bumps), and the implicit_dynamic auto-promotion in
    /// <see cref="EnsureDynamic"/> (which doesn't invalidate the persistent
    /// buffer) bumps explicitly. Bumping more often than strictly necessary
    /// (e.g. on the compaction) is safe — it just costs one
    /// re-transform at the next query setup, which was the per-query status
    /// quo before this chunk.</summary>
    internal int _derivationGen;

    /// <summary>cached output of the static transform chain
    /// (MetaWrapperUnfold → ClausePipeline → ModuleRewrite) over every
    /// consulted module, plus the user-module locals set and the set of
    /// rewritten-clause head functor ids. A pure function of the module
    /// manifests, the mode table, the dynamic-functor set and the
    /// precompiled module locals — all of which bump
    /// <see cref="_derivationGen"/> when they change. Between consults,
    /// every query reuses this instead of re-transforming the whole program
    /// (the ~600-line prelude included) per query.</summary>
    internal List<Clause>? _staticRewriteClauses;
    internal HashSet<int>? _staticRewriteUserLocals;
    internal HashSet<int>? _staticRewriteHeadFids;
    internal int _staticRewriteGen = -1;

    /// <summary>per-module locals sets computed by the static
    /// rewrite pass (the same `locals` each module's ModuleRewrite context
    /// gets), cached alongside <see cref="_staticRewriteUserLocals"/>. The
    /// dynamic-clause rewrite consults it so a dynamic clause attributed to
    /// a non-user module (see <see cref="_dynamicSeedModule"/>) mangles its
    /// body calls against that module's locals — matching the entry's
    /// static bytecode, which ShmoCompiler mangled under the per-file
    /// module name.</summary>
    internal Dictionary<string, HashSet<int>>? _staticRewriteModuleLocals;

    /// <summary>Per-module transform cache underneath the whole-program
    /// <see cref="_staticRewriteClauses"/> snapshot. When a derivation bump
    /// forces the regenerate branch, only the modules whose manifest actually
    /// changed re-run the transform chain — the rest reuse their previous
    /// rewritten clause lists verbatim (same Clause objects, same MetaTransform
    /// helper ids), which also keeps their compiled-predicate cache entries
    /// valid. The key fingerprints every transform input that varies per
    /// module: the clause list identity (reference + element-wise reference
    /// snapshot — append-only growth, reconsult and in-place hook re-expansion
    /// all change it), the public/import/export surface sizes, the mode-table
    /// version, opaqueness, and the codegen flags. A module that regenerates
    /// (or vanishes) drops its old head fids from the static compiled cache —
    /// the targeted version of the old blanket Clear, preserving the
    /// "nothing compiled outlives its clauses' derivation" invariant.</summary>
    internal sealed class ModuleTransformEntry
    {
        public required object ClausesRef;
        /// <summary>Element-wise reference snapshot of the manifest's clause
        /// list at build time. Compared by reference per element: an in-place
        /// interior replacement (the in-file hook re-expansion pass rewrites
        /// clauses without changing count or endpoints) must invalidate.</summary>
        public required Clause[] ClauseSnapshot;
        public required int PublicCount;
        public required int ImportCount;
        public required int ExportCount;
        public required int ModesVersion;
        public required bool Opaque;
        public required bool DebugCodegen;
        public required bool InlineIte;
        public required int BundleLocalsCount;
        /// <summary>The distinct static Module:Goal resolutions this transform
        /// performed (null when it had none). Revalidated per reuse against
        /// the live resolver — a module load only re-transforms the modules
        /// whose qualified goals now resolve differently.</summary>
        public required Dictionary<(string Mod, string Name, int Arity), string?>?
            QualifiedResolutions;
        /// <summary>ADR-056: the meta-argument specs the transform looked up,
        /// revalidated per reuse like the qualified resolutions.</summary>
        public required Dictionary<(int Fid, string? Local), int[]?>? MetaArgLookups;
        /// <summary>ADR-038 (amendment): the global-view lookups the transform
        /// made for a module that owns its dynamics, revalidated like the
        /// qualified resolutions.</summary>
        public required Dictionary<int, bool>? GlobalLookups;
        /// <summary>ADR-038 (fifth amendment): what the transform of text
        /// without <c>:- module/2</c> looked up in <c>user</c>'s imports.</summary>
        public required Dictionary<int, string?>? UserImportLookups;
        public required List<Clause> Rewritten;
        public required HashSet<int> Locals;
        public required HashSet<int> HeadFids;
    }
    internal readonly Dictionary<string, ModuleTransformEntry> _moduleTransformCache = new();

    internal static bool ClauseSnapshotMatches(Clause[] snapshot, List<Clause> live)
    {
        if (snapshot.Length != live.Count) return false;
        for (int i = 0; i < snapshot.Length; i++)
            if (!ReferenceEquals(snapshot[i], live[i])) return false;
        return true;
    }

    /// <summary>ADR-030 staleness guard for the per-module reuse above: the
    /// head fids whose last clause had its redundant trailing cut elided in the
    /// previous product build. Elision is a WHOLE-program analysis, so a
    /// reused module's compiled predicate can go stale when a different
    /// module's regeneration flips its callees' det-ness — the build compares
    /// the fresh elided set against this one and drops the flipped fids.</summary>
    internal HashSet<int>? _lastElidedStaticFids;

    /// <summary>Drops compiled static-cache entries for <paramref name="fids"/>,
    /// keeping the merged skip-compile cache in step (same fallback precedence
    /// as <see cref="DropDynamicPredicateCacheEntry"/>).</summary>
    internal void DropStaticCompiledFids(IEnumerable<int> fids)
    {
        foreach (int fid in fids)
        {
            if (!_staticPredicateCache.Remove(fid)) continue;
            var merged = _skipCompileMergedCache;
            if (merged is null) continue;
            if (_dynamicPredicateCache.TryGetValue(fid, out var dyn))
                merged[fid] = dyn;
            else if (_precompiledClauseCache.TryGetValue(fid, out var pre))
                merged[fid] = pre;
            else
                merged.Remove(fid);
        }
    }

    /// <summary>The compiled program product: everything query setup derives
    /// from the static + dynamic program alone — compiled predicates
    /// partitioned into the ADR-015 static / dynamic regions, the rerouted
    /// leftovers for the query overlay, and the cacheable-head set. A query
    /// only ever adds the synthetic <c>__query__</c> clause (plus its
    /// <c>$shum_q_</c> helpers) on top, so between program changes every query
    /// reuses this instead of re-compiling / re-partitioning / re-probing
    /// the whole program (the per-query cost scaled linearly with program
    /// size — ~32 ms per trivial query at 5000 clauses). Validity:
    /// <see cref="DerivationGen"/> (consults, abolish, functor-set changes),
    /// <see cref="ProgramStamp"/> (per-functor dynamic mutations),
    /// reference-equality of the static link (every external
    /// invalidation site nulls <c>_staticLink</c>), and the debug-codegen
    /// flags.</summary>
    internal sealed class CompiledProgramProduct
    {
        public required int DerivationGen;
        public required int ProgramStamp;
        public required bool EmitDebugInfo;
        public required bool DebugCodegen;
        /// <summary>The static link the reroute ran against (null when the
        /// product was built before any static link existed; patched to the
        /// freshly-built link by the setup that builds it).</summary>
        public Shumway.Compiler.Wam.Linker.LinkResult? StaticLinkRef;
        public required List<Shumway.Compiler.Wam.CompiledPredicate> StaticPreds;
        public required List<Shumway.Compiler.Wam.CompiledPredicate> DynamicPreds;
        /// <summary>The functors of <see cref="DynamicPreds"/>.</summary>
        public required HashSet<int> DynamicFunctors;
        /// <summary>True once a setup left the compile of a mutated dynamic
        /// predicate in <see cref="DynamicPreds"/> as it was
        /// (<see cref="DeferStaleDynamicPredicates"/>): the list serves no
        /// link from then on, only the next full build replaces it.</summary>
        public bool DynamicPredsDeferred;
        /// <summary>Static-classified predicates absent from the cached
        /// static link (fresh MetaTransform helpers of a recompiled dynamic
        /// predicate) — linked into every query's overlay instead.</summary>
        public required List<Shumway.Compiler.Wam.CompiledPredicate> ExtraQueryPreds;
        public required HashSet<int> CacheableFunctors;
    }

    internal CompiledProgramProduct? _programProduct;

    /// <summary>Bumped by every per-functor invalidation that does not move
    /// <see cref="_derivationGen"/> (assertz / asserta / retract on an
    /// existing dynamic functor) — the compiled program
    /// product contains that functor's compile and must rebuild.</summary>
    internal int _programStamp;

    /// <summary>module attribution for dynamic predicates whose
    /// clauses came from a named module: bundle dynamic-seed rehydration
    /// (<see cref="LoadEntryFromBytecode"/>) and source-carrying bundle
    /// entries consulted under the entry's module name. A fid absent here
    /// rewrites under the default user context (runtime asserts, plain
    /// ConsultString — unchanged behaviour). used to sidestep
    /// this by forcing every module-less .shmo to module "user", which made
    /// two module-less files unlinkable (duplicate_module) and aliased
    /// their locals.</summary>
    internal readonly Dictionary<int, string> _dynamicSeedModule = new();

    /// <summary>per-functor cache of the dynamic clause lists'
    /// transform + rewrite (ClausePipeline + ModuleRewrite under the
    /// user-module dynamic context, including any MetaTransform helper
    /// clauses the pipeline synthesised, whose head fids are recorded
    /// alongside). An entry drops when its functor's clause list mutates
    /// (<see cref="InvalidateDynamicCache"/>) or when the rewrite-context
    /// inputs it was built under changed — recorded per entry as the
    /// locals set instance (the per-module transform cache reuses the same
    /// HashSet while its module is unchanged, so reference equality is an
    /// exact fingerprint) plus the mode-table version. Entries survive
    /// derivation bumps whose regeneration didn't touch their module —
    /// the old whole-table clear per derivation recompiled every dynamic
    /// predicate at every product build of a library load.</summary>
    internal readonly Dictionary<int, (List<Clause> Clauses, List<int> HeadFids,
            object LocalsRef, int ModesVersion)>
        _dynamicRewriteCache = new();

    /// <summary>Stable empty-locals sentinel for dynamic rewrite contexts —
    /// a fresh <c>new HashSet&lt;int&gt;()</c> per build would defeat the
    /// reference-equality validity check above.</summary>
    internal static readonly HashSet<int> EmptyLocalsSentinel = new();

    private static readonly Dictionary<int, string> NoImports = new();

    /// <summary>ADR-038: <paramref name="module"/>'s import table, for a
    /// rewrite of clauses that belong to it but live in the dynamic store.
    /// Without it a call there to an imported predicate stays bare and
    /// misses the importer's <c>Source$name</c>.</summary>
    internal IReadOnlyDictionary<int, string> ImportsOf(string module)
        => _modules.TryGetValue(module, out var manifest) ? manifest.Imports : NoImports;

    /// <summary>ADR-030 elision-result cache across product builds. The
    /// elision decisions are a pure function of the eligible (static) clause
    /// content, the defined-indicator set, and the per-indicator eligibility
    /// (dynamic-ness) — dynamic clause bodies are never analyzed (ineligible
    /// predicates never enter the det set). So when no module re-transformed
    /// and both fid sets match, the previous build's substitution map
    /// (original clause → elided clause) replays in O(N) reference probes
    /// instead of re-running the whole-program fixpoint.</summary>
    internal Dictionary<Clause, Clause>? _elideSubstitutions;
    internal HashSet<int>? _elideKeyHeadFids;
    internal HashSet<int>? _elideKeyDynFids;

    /// <summary>merged skip-compile cache (the per-query merge
    /// of <see cref="_precompiledClauseCache"/> +
    /// <see cref="_staticPredicateCache"/> + <see cref="_dynamicPredicateCache"/>,
    /// dynamic winning, exactly the precedence the per-query merge used).
    /// Maintained incrementally: nulled wherever
    /// <see cref="_staticPredicateCache"/> is cleared, kept in step with
    /// every <see cref="_dynamicPredicateCache"/> add / remove
    /// (<see cref="DropDynamicPredicateCacheEntry"/>).</summary>
    internal Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? _skipCompileMergedCache;

    /// <summary>link metadata derived from
    /// <see cref="_staticLink"/> + <see cref="_dynamicLink"/>:
    /// <see cref="_persistentAddressesCache"/> is the merged real address
    /// map (fed to the query linker as external symbols — it must not
    /// contain aliases, or a query call site to a module-local predicate's
    /// bare name would link-resolve and break module visibility);
    /// <see cref="_persistentAddressBaseCache"/> additionally carries the
    /// bare-name aliases for module-local predicates (the
    /// meta-call alias loop, hoisted out of the per-query path);
    /// <see cref="_persistentPredsByAddressCache"/> is the merged
    /// predicates-by-address map. All three are rebuilt exactly when the
    /// persistent regions are rebuilt (<c>builtPersistentNow</c>); every
    /// <see cref="_staticLink"/> invalidation also forces that via
    /// <see cref="InvalidatePersistent"/>, and the link results themselves
    /// are immutable (the switch-table mirror mutates
    /// <c>_dynamicLink.SwitchTables</c> only, which is why the merged
    /// switch-table list is still rebuilt per query).</summary>
    internal Dictionary<int, int>? _persistentAddressesCache;
    internal Dictionary<int, int>? _persistentAddressBaseCache;

    /// <summary>ADR-056: the bare names of <c>user</c>'s predicates in the
    /// persistent regions, apart from <see cref="_persistentAddressBaseCache"/>:
    /// a meta-call resolves them, a call compiled into a clause does not.
    /// Replaced with the base, never changed in place.</summary>
    internal Dictionary<int, int>? _persistentAliasBaseCache;
    internal Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? _persistentPredsByAddressCache;

}
