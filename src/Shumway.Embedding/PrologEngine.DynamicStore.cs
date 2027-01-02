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
    // ============================================================================
    // Dynamic predicate runtime store (asserts / retracts)
    // ============================================================================

    /// <summary>Adds <paramref name="clause"/> to the end of its predicate's
    /// dynamic clause list. The predicate must have been declared
    /// <c>:- dynamic foo/N</c> previously (in any module). Returns the
    /// head's functor id (the caller needs it for the
    /// incremental dispatch update; returning it avoids a second
    /// extraction's string intern).</summary>
    internal int Assertz(Clause clause) => Assertz(clause, ExtractHeadFunctorId(clause));

    /// <summary>As <see cref="Assertz(Clause)"/>, under the store key
    /// <paramref name="fid"/>: a modern module's predicate keeps its bare
    /// head and is keyed by its mangled name (ADR-038, amendment).</summary>
    internal int Assertz(Clause clause, int fid)
    {
        InstallPendingClauses(null, fid);
        clause = Shumway.Compiler.Ast.ClauseBodyConversion.Convert(clause);
        EnsureDynamic(fid);
        _dynStore.AppendClause(fid, clause);
        InvalidateDynamicCache(fid);
        return fid;
    }

    /// <summary>Adds <paramref name="clause"/> at the front of its predicate's
    /// dynamic clause list. Returns the head's functor id.</summary>
    internal int Asserta(Clause clause) => Asserta(clause, ExtractHeadFunctorId(clause));

    internal int Asserta(Clause clause, int fid)
    {
        InstallPendingClauses(null, fid);
        clause = Shumway.Compiler.Ast.ClauseBodyConversion.Convert(clause);
        EnsureDynamic(fid);
        _dynStore.PrependClause(fid, clause);
        InvalidateDynamicCache(fid);
        // persistent invalidation moved into
        // PrependDynamicClauseIncremental — the in-place path can
        // handle most indexed-dynamic asserta cases now, and only
        // genuinely-unhandled ones force a rebuild.
        return fid;
    }

    /// <summary>Removes the first clause whose <see cref="Clause"/> is
    /// structurally equal to <paramref name="clause"/>. Returns
    /// <c>true</c> if a match was removed.</summary>
    internal bool RemoveDynamic(Clause clause)
    {
        int fid = ExtractHeadFunctorId(clause);
        InstallPendingClauses(null, fid);
        if (!_dynStore.TryGetClauses(fid, out var list)) return false;
        for (int i = 0; i < list.Count; i++)
        {
            if (TermsStructurallyEqual(list[i].Term, clause.Term))
            {
                _dynStore.RemoveClauseAt(fid, i);
                InvalidateDynamicCache(fid);
                return true;
            }
        }
        return false;
    }

    /// <summary>Removes <paramref name="clause"/>, by identity, from the store
    /// alone: for a load outside any query, whose code the next setup links
    /// from the store. False when it is no longer there.</summary>
    internal bool RemoveDynamicClause(int fid, Clause clause)
    {
        if (!_dynStore.HasClauses(fid)) return false;
        int idx = _dynStore.PhysicalClauses(fid).IndexOf(clause);
        if (idx < 0) return false;
        _dynStore.RemoveClauseAt(fid, idx);
        InvalidateDynamicCache(fid);
        return true;
    }

    /// <summary>Snapshot of currently asserted clauses for a given functor —
    /// used by the runtime <c>retract/1</c> path to enumerate candidates
    /// before unifying with the user's pattern.</summary>
    internal IReadOnlyList<Clause> DynamicClausesFor(int functorId)
    {
        InstallPendingClauses(null, functorId);
        return ClausesInStore(functorId);
    }

    /// <summary>The clauses the store holds for a predicate, as they are: the
    /// engine's own readers, which install nothing an attached library holds
    /// (ADR-075, decision 9).</summary>
    private IReadOnlyList<Clause> ClausesInStore(int functorId)
    {
        return _dynStore.TryGetClauses(functorId, out var list)
            ? list
            : Array.Empty<Clause>();
    }

    /// <summary>The fewest instructions a snapshot of <paramref name="fid"/>
    /// would have: each clause's code in the buffer's chain, less the two
    /// the chain adds to it (its link and its visibility check), and two a
    /// clause for one the chain does not hold.</summary>
    internal int SnapshotInstructionsAtLeast(int fid)
    {
        if (!_dynStore.TryGetClauses(fid, out var clauses)) return 0;
        if (_persistentProgram is not { } program
            || !DynChains.Chains.TryGetValue(fid, out var chain) || chain.Entries.Count == 0)
            return 2 * clauses.Count;
        long least = 0;
        foreach (var entry in chain.Entries)
        {
            if (entry.Retired || entry.ChunkAddr < 0 || entry.ChunkLength <= 0
                || entry.ChunkAddr + entry.ChunkLength > program.Length)
                continue;
            int instructions = 0;
            for (int pc = entry.ChunkAddr, end = entry.ChunkAddr + entry.ChunkLength; pc < end;)
            {
                int size = Shumway.Core.OpcodeTable.Get((Shumway.Core.Opcode)program[pc]).Size;
                if (size <= 0) break;
                pc += size;
                instructions++;
            }
            least += System.Math.Max(0, instructions - 2);
        }
        return (int)System.Math.Min(least, int.MaxValue);
    }

    /// <summary>ADR-023 — compiles a STATIC-style snapshot of dynamic predicate
    /// <paramref name="fid"/>'s currently-visible clauses (a plain
    /// <c>try_me_else</c> chain, no <c>enter_dynamic</c> / <c>check_visible</c>),
    /// for Tier-1 IL promotion. Reuses the same transformed clauses the dynamic
    /// bytecode is built from (<see cref="_dynamicRewriteCache"/>, populated at
    /// query setup), filtered to this predicate's own clauses — the MetaTransform
    /// helper clauses it may have spawned are separate predicates. Returns null
    /// when the predicate has no visible clauses or its rewrite cache isn't built
    /// yet; <see cref="IlPromotionStore"/> treats null as a retry, not a permanent
    /// rejection. A later mutation evicts the snapshot (see
    /// <see cref="InvalidateDynamicCache"/>).</summary>
    internal Shumway.Compiler.Wam.CompiledPredicate? BuildDynamicSnapshot(int fid)
    {
        // Mutated since the last setup: the sources below may not show it. A
        // predicate whose compile the setup left for the next full build
        // (DeferStaleDynamicPredicates) is rewritten here, from the store.
        if (_snapshotStaleFids.Contains(fid)
            && (_productStaleDynamicFids.Contains(fid) || !RewriteDeferredDynamicPredicate(fid)))
            return null;
        // The clauses the setup compiled the predicate from, in its order: a
        // predicate declared dynamic in a module keeps its source clauses in
        // the module (the static rewrite), and what was asserted since is in
        // the store (the dynamic rewrite), after them.
        var own = new List<Clause>();
        if (_staticRewriteClauses is { } sources
            && _staticRewriteHeadFids is { } sourceHeads && sourceHeads.Contains(fid))
            foreach (var c in sources)
                if (HeadFunctorIdOf(c) == fid) own.Add(c);
        bool fromModule = own.Count > 0;
        if (_dynamicRewriteCache.TryGetValue(fid, out var entry))
            for (int i = 0; i < entry.Clauses.Count; i++)
                if (entry.HeadFids[i] == fid) own.Add(entry.Clauses[i]);
        if (own.Count == 0) return null;
        // ADR-015: compiled code tries a clause with a float as its first
        // argument for every call, and under arity_compat that leaves a
        // choice point the chain does not. Such a predicate has no snapshot.
        if (_flags.ArityCompat && DynChains.Chains.TryGetValue(fid, out var chainOfFid) && chainOfFid.HasFloatKeys)
            return null;
        var store = new List<Clause>(ClausesInStore(fid));
        // ADR-015: under arity_compat the snapshot leaves the choice points
        // the chain leaves, which the first argument alone decides.
        var snap = new Shumway.Compiler.Wam.PredicateCompiler
            {
                EmitDebugInfo = _flags.EmitDebugInfo,
                FirstArgumentOnly = _flags.ArityCompat,
            }
            .Compile(own, _literalPools.Strings, _literalPools.Floats, _literalPools.BigInts,
                isDynamic: false, failStubAddr: 0,
                imageLiterals: _literalPools.Images);
        // ADR-034 — mark the snapshot so caller-side inlining knows this
        // "static-looking" predicate is really a dynamic whose truth can
        // change; having rules (per the raw source clauses — the transformed
        // ones may have been rewritten) gates checked caller-inlining.
        snap.IsDynamicSnapshot = true;
        snap.SnapshotHasRules = HasRule(store) || HasRule(StaticClausesFor(fid));
        // The snapshot's bytecode is only a compile's input, so nothing
        // keeps its literals referenced while it compiles on the worker:
        // it carries their values, taken here on the engine's thread.
        snap.LiteralView = _literalPools.ViewsFor(snap.Bytecode);
        NoteSnapshotSource(snap, fid, fromModule, store);
        return snap;
    }

    /// <summary>ADR-041, fact tables (rule 9): whether no clause of the
    /// predicate has a body, for a bundle's bake: such a predicate is
    /// answered from its table where the bundle loads, and no snapshot of it
    /// is baked. The dispatch reads the same of the chain
    /// (<see cref="DynamicCodePatcher.FactDispatch"/>).</summary>
    internal bool IsOfFactsAlone(int fid) => !HasRule(ClausesInStore(fid));

    private static bool HasRule(IReadOnlyList<Clause> clauses)
    {
        for (int i = 0; i < clauses.Count; i++)
            if (clauses[i].Kind == Shumway.Compiler.Ast.ClauseKind.Rule) return true;
        return false;
    }

    /// <summary>ADR-054: the snapshot of a dynamic predicate linked into
    /// <paramref name="engine"/>'s code space as a shadow region, for the wasm
    /// tier. A module can hand any instruction back to the interpreter, which
    /// then needs the bytecode it came from at a real address; the shadow is
    /// that bytecode, appended the way a mid-query assert appends, and never
    /// moved until the code space is built again.
    ///
    /// <para>The shadow is linked under a functor of its own, so a call inside
    /// it to the predicate itself resolves to the predicate's live
    /// enter_dynamic chain, not to the shadow: a recursive call that starts
    /// after a mutation reaches the predicate as it is then. No name maps to
    /// the shadow's address. The snapshot returned keeps the predicate's own
    /// functor, which is what the module is installed under.</para></summary>
    /// <summary>Dynamic functors mutated since the rewrite caches last held
    /// them: no snapshot is taken from those caches until a full build
    /// rebuilds them, or a snapshot has the predicate rewritten for itself
    /// (<see cref="RewriteDeferredDynamicPredicate"/>) once a setup has run
    /// since the mutation.</summary>
    internal readonly HashSet<int> _snapshotStaleFids = new();

    internal DynamicShadow BuildShadowSnapshot(Activation engine, int fid)
        => BuildShadowSnapshot(engine, fid, null);

    /// <summary>The same over <paramref name="taken"/>, a snapshot of the
    /// predicate already built from the clauses it still has: a module
    /// compiled from it aside is installed over this very bytecode.</summary>
    internal DynamicShadow BuildShadowSnapshot(Activation engine, int fid,
        Shumway.Compiler.Wam.CompiledPredicate? taken)
    {
        // Its float literals would be read from the bundle's pool, and the
        // snapshot is compiled against the engine's.
        if (_precompiledFloatPool.ContainsKey(fid))
            return new DynamicShadow(null, 0, "dynamic with a precompiled float pool");
        if (engine.CurrentProgram is null
            || engine.CurrentFunctorAddresses is not Shumway.Core.LayeredIntMap<int> addrMap
            || engine.SwitchTables is null
            || !ChainPatcher.OpenQueriesHaveRoom(engine, 0))
            return new DynamicShadow(null, 0);
        var snap = taken ?? BuildDynamicSnapshot(fid);
        if (snap is null || !ChainPatcher.OpenQueriesHaveRoom(engine, snap.Bytecode.Length))
            return new DynamicShadow(null, 0);

        var (atomId, arity) = FunctorTable.Lookup(fid);
        string name = AtomTable.GetById(atomId)?.Name ?? "";
        int shadowFid = FunctorTable.Intern(
            AtomTable.Intern(GeneratedNames.Snapshot + name, permanent: true).Id, arity);
        var clone = new Shumway.Compiler.Wam.CompiledPredicate(
            snap.Bytecode, shadowFid, snap.Arity, snap.ClauseCount, snap.CallSites,
            snap.DispatchSites, snap.SwitchTables, snap.SwitchTableIdSites,
            snap.SourcePosition, snap.ClauseSourcePositions)
        { PoolsRef = snap.PoolsRef };

        bool ownsHost = EngineOwnsHostBuffer(engine);
        int loadOffset = engine.ProgramLength;
        int tableBase = ChainPatcher.SharedTableBase(engine);
        var link = new Shumway.Compiler.Wam.Linker().Link(
            new[] { clone }, loadOffset,
            externalSymbols: new OutlivingSymbols(engine, addrMap),
            switchTableIdBase: tableBase);
        int at = engine.AppendCode(link.Bytecode);
        var table = GetOrCreateChainTable(engine);
        ChainPatcher.NoteCodeUnit(table, link.Bytecode, LinkAtomIds(link));
        // ADR-049 (point 17): a load patches it for the calls running in it.
        (table.SnapshotCopies ??= new()).Add(new SnapshotCopy(at, at + snap.Bytecode.Length, fid,
            new WeakReference<Shumway.Compiler.Wam.CompiledPredicate>(snap)));
        ChainPatcher.ShareTables(engine, link.SwitchTables, tableBase, adopt: ownsHost);
        SyncOrInvalidateAfterMutation(engine, ownsHost);
        RefreshLiteralPoolsIfChanged(engine);
        engine.BumpProgramGeneration();
        return new DynamicShadow(snap, at);
    }

    /// <summary>ADR-023 build-time persist (for <c>--with-compiled-il</c> / <c>--exe</c>
    /// bundles) — like <see cref="BuildDynamicSnapshot"/>, but returns null when the
    /// snapshot references a string / float / bigint literal that is not already in
    /// this engine's (bundle-loaded) literal pools. Those literals are referenced by
    /// pool index, and the persisted IL bakes the index. A runtime process that loads
    /// the bundle populates its pools from the bundle bytecode only — it never compiles
    /// the snapshot — so a snapshot-only literal would not be present at that index and
    /// the baked IL would read the wrong value. Atoms and functors are patched by name
    /// at load (<see cref="IlPatchKind"/>), so they are always safe; only the three
    /// index-addressed pools constrain persistability. A predicate that fails this test
    /// is simply not baked — it stays Tier-0 and (in a JIT process) runtime-promotes
    /// normally. Returns null exactly when not safe to persist.</summary>
    internal Shumway.Compiler.Wam.CompiledPredicate? BuildPersistableDynamicSnapshot(int fid)
    {
        int s0 = _literalPools.Strings.Version;
        int b0 = _literalPools.BigInts.Version;
        int i0 = _literalPools.Images.Version;
        var snap = BuildDynamicSnapshot(fid);
        if (snap is null) return null;
        // Float literals are value-baked into the IL (ldc.r8), so a snapshot-only
        // float is fine. Strings / bigints are still index-addressed and would
        // mis-read at runtime, so a snapshot that introduces one stays Tier-0.
        if (_literalPools.Strings.Version != s0
            || _literalPools.BigInts.Version != b0
            || _literalPools.Images.Version != i0)
            return null;
        return snap;
    }

    /// <summary>True iff the given functor was declared
    /// <c>:- dynamic</c>. Exposed to <c>MetaBuiltins.Retract</c> /
    /// <c>Abolish</c> so they can raise the ISO
    /// <c>permission_error(modify, static_procedure, _)</c> rather than
    /// silently failing on a static predicate.</summary>
    internal bool IsDynamic(int functorId) => _dynStore.IsDynamic(functorId);

    /// <summary>True when any loaded module declared this functor
    /// <c>:- multifile</c>. Reported by predicate_property/2.</summary>
    internal bool IsMultifileFunctor(int functorId)
    {
        foreach (var m in _modules.Values)
            if (m.MultifileFunctors.Contains(functorId)) return true;
        return false;
    }

    /// <summary>Snapshot of every functor declared <c>:- dynamic</c>.
    /// Used by <c>garbage_collect_clauses/0</c> to iterate them.
    ///</summary>
    internal IEnumerable<int> AllDynamicFunctors() => _dynStore.Functors.ToArray();

    // single spare buffer reused across retract/1's remaining-
    // candidates snapshots (the ISO call-time view copied at CP-push time).
    // One buffer covers the overwhelmingly common case (non-nested retract);
    // a nested enumeration that misses simply allocates, exactly like the
    // pre-431 code. Lifecycle: the buffer is exclusively owned by one
    // enumeration from Rent until the matching Return, which fires at
    // exactly one of (a) the resume's no-further-match failure, (b) the
    // resume's last-candidate success (no new CP pushed), or (c) the CP's
    // OnPrune when a cut discards it (fired exactly once, and
    // cleared on pop so a resumed CP can never also prune). Discard paths
    // with no hook (exception unwind, query teardown) just drop the buffer
    // to the .NET GC — same as pre-431, never a double-hand-out.

    /// <summary>returns a buffer with at least
    /// <paramref name="minLength"/> slots for a retract tail snapshot,
    /// reusing the per-engine spare when it fits.</summary>
    /// <summary>Registers a retract/1 enumeration's uncopied view so store
    /// mutations are reported to it. Paired with
    /// <see cref="CloseClauseWindow"/> on exhaustion, prune, or copy-out.</summary>
    internal void OpenClauseWindow(int fid, DynamicClauseStore.IClauseWindow w)
        => _dynStore.OpenWindow(fid, w);

    internal void CloseClauseWindow(int fid, DynamicClauseStore.IClauseWindow w)
        => _dynStore.CloseWindow(fid, w);

    /// <summary>Clauses copied out of live lists by retract enumerations —
    /// the window's exact cost measure.</summary>
    /// <summary>The most text <c>with_output_to/2</c> captures before it
    /// refuses with <c>resource_error(text_length)</c>: what a term can hold.
    /// Lower only for tests, which reach the refusal without writing tens of
    /// millions of characters first.</summary>
    internal int CaptureCeiling { get; set; } = Shumway.Core.Cell.MaxPstrLength;

    internal long ClausesCopiedOut
    {
        get => _dynStore.ClausesCopiedOut;
        set => _dynStore.ClausesCopiedOut = value;
    }

    /// <summary>The first-argument index over <paramref name="fid"/>'s live
    /// clause list, or null when it has no clauses. Built on first use.</summary>
    /// <summary>Clauses retract/1 has actually tried to unify with. The index
    /// exists to keep this near the number of retracts instead of near their
    /// product with the predicate's size, so it is the exact measure of
    /// whether the index is working.</summary>
    internal long RetractCandidatesTried;

    /// <summary>Facts asserted as the image of their head (ADR-063): the ones
    /// that built no term and ran no clause compiler.</summary>
    internal long ImageFactsAsserted;

    /// <summary>Clauses clause/2 has tried to unify with: the candidates its
    /// prefilter could not rule out.</summary>
    internal long ClauseCandidatesTried;

    /// <summary>Clauses clause/2 has looked at to choose its candidates —
    /// the static ones from the functor index, the dynamic ones through the
    /// first-argument index when the pattern keys one. A keyed lookup keeps
    /// it near the number of candidates; a walk of the whole predicate, or
    /// of the whole program, would not.</summary>
    internal long ClauseCandidatesScanned;

    /// <summary>Builds of the static clause index: one per program change
    /// that a lookup follows, never one per lookup.</summary>
    internal long StaticClauseIndexBuilds;

    /// <summary>The physical clause list, tombstones included — the retract
    /// path only. Everything else reads through the dense accessors, which
    /// compact first, so a tombstone cannot reach anything that shows a
    /// clause to a program.</summary>
    internal ClauseList PhysicalClausesFor(int fid)
    {
        InstallPendingClauses(null, fid);
        return _dynStore.HasClauses(fid)
            ? _dynStore.PhysicalClauses(fid)
            : new ClauseList();
    }

    /// <summary>Compacts every slot holding tombstones — called at the
    /// query-setup safe point; a never-returning query compacts through the
    /// store's proportional trigger instead.</summary>
    // Between queries nothing holds a position, so a slot is closed up
    // earlier than a retract would: at one tombstone in eight.
    internal void CompactClauseSlots() => _dynStore.CompactSlotsPast(8);

    internal long ClauseSlotCompactions => _dynStore.Compactions;

    internal DynamicClauseIndex? ClauseIndexFor(int fid)
    {
        InstallPendingClauses(null, fid);
        // Over the physical list: the index's positions are slot positions,
        // and the dense accessor would compact once per retract.
        return _dynStore.HasClauses(fid) && _dynStore.PhysicalClauses(fid).Count > 0
            ? _dynStore.IndexFor(fid, _dynStore.PhysicalClauses(fid))
            : null;
    }

    /// <summary>Index rebuilds forced by a clause list that had been mutated
    /// outside the store — zero unless something escaped the chokepoint.</summary>
    internal long ClauseIndexRebuilds => _dynStore.IndexRebuilds;

    internal Clause[] RentRetractSnapshot(int minLength) => _dynStore.RentRetractSnapshot(minLength);

    /// <summary>hands a snapshot buffer back for reuse. Clears
    /// the used range so the pool never pins retracted clause ASTs alive,
    /// and keeps the larger of (current spare, returned buffer), capped so
    /// one huge predicate can't park a giant array on the engine.</summary>
    internal void ReturnRetractSnapshot(Clause[] buffer, int usedCount)
        => _dynStore.ReturnRetractSnapshot(buffer, usedCount);

    /// <summary>Removes the clause object identical to <paramref name="clause"/>
    /// from the dynamic store (used after the runtime caller has matched it
    /// via unification on a materialised heap copy). When ADR-015 chunk C
    /// chain state exists for the functor, also patches the matching
    /// clause's <c>died</c> slot in the running program's bytecode so an
    /// already-compiled dispatch's <c>check_visible</c> filters it out
    /// from now on.</summary>
    // ---- clause references (asserta/2, clause/3, erase/1) ----
    // Opaque ids handed out lazily per Clause object (the dynamic store
    // keeps the identical instance from assert to retract, so identity is
    // the stable key; clause_3_02 requires the same clause to yield the
    // same reference on every lookup). A reference goes when its clause
    // leaves the store, so one that is here is of a live clause, and a
    // program that asserts and erases for ever keeps none.
    private long _nextClauseRefId = 1;
    private readonly Dictionary<long, (int Fid, Clause Clause)> _clauseRefsById = new();
    private readonly Dictionary<Clause, long> _clauseRefIds = new(ReferenceEqualityComparer.Instance);

    internal long ClauseRefFor(int fid, Clause clause)
    {
        if (_clauseRefIds.TryGetValue(clause, out long id)) return id;
        _dynStore.Released ??= ForgetClauseRef;
        id = _nextClauseRefId++;
        _clauseRefIds[clause] = id;
        _clauseRefsById[id] = (fid, clause);
        return id;
    }

    /// <summary>The clause references the engine holds.</summary>
    internal int ClauseRefCount => _clauseRefsById.Count;

    private void ForgetClauseRef(Clause clause)
    {
        if (!_clauseRefIds.TryGetValue(clause, out long id)) return;
        _clauseRefIds.Remove(clause);
        _clauseRefsById.Remove(id);
    }

    internal bool TryGetClauseByRef(long id, out int fid, out Clause clause)
    {
        if (_clauseRefsById.TryGetValue(id, out var e))
        {
            (fid, clause) = e;
            return true;
        }
        fid = 0;
        clause = null!;
        return false;
    }

    internal bool RemoveDynamicByReference(
        Activation engine, int functorId, Clause clause, int knownIndex = -1)
    {
        if (!_dynStore.HasClauses(functorId)) return false;
        // Physical, tombstones included: knownIndex is a slot position from
        // the retract scan, and asking for the dense view here would compact
        // once per retract — the very shift the tombstones defer.
        var list = _dynStore.PhysicalClauses(functorId);
        // retract's first step scans the live list, so it
        // already knows the match's index — trust it after a cheap
        // reference check instead of an O(N) IndexOf (Blint: 80K
        // retracts × an ~125-entry IndexOf walk). The resume path
        // scans a tail snapshot whose indices don't map; it passes -1.
        int idx = knownIndex >= 0 && knownIndex < list.Count
                  && ReferenceEquals(list[knownIndex], clause)
            ? knownIndex
            : list.IndexOf(clause);
        if (idx < 0) return false;
        _dynStore.RemoveClauseAt(functorId, idx);
        InvalidateDynamicCache(functorId);
        // a retract from a non-owner engine (a nested query
        // rebuilt the host buffer since this engine's setup) patches only
        // this engine's buffer; the host's newer buffer would keep the
        // clause visible on cross-query reuse. Force a rebuild from the
        // (already-updated) store. Owner engines pay nothing.
        if (!EngineOwnsHostBuffer(engine)) InvalidateLayout(statics: false, "retract by a non-owner");
        // patch by clause identity, not by store index. The
        // index-based patch was sound when the single chain mirrored
        // _dynamicClauses 1:1; with per-engine chain tables an engine's
        // chain can lag the store (a broadcast skipped by a guard, or
        // entries added while this engine didn't exist), so the store
        // index lands on the wrong entry — killing a live clause in
        // this engine's own view while the retracted one stays visible
        // (observed as Logtalk's loading-stack "ghost" entries).
        PatchDiedFromChainByClause(engine, functorId, clause);
        // reclaim accumulated dead clauses from the chain
        // when it's safe (no in-progress enumeration of this
        // predicate). An assert+retract loop (e.g. next_char_i) would
        // otherwise grow the chain with retracted-but-still-linked
        // clauses that every dispatch must skip via check_visible —
        // profiling Blint showed 99.3% of dynamic dispatch walking
        // dead clauses.
        TryReclaimDeadDynamicChain(engine, functorId);
        // broadcast the retract to every other live engine's
        // buffer (matched by clause identity — chain entries hold the same
        // Clause objects the store held), so a suspended outer query's
        // dispatch also stops seeing the clause when it resumes.
        StackDiag("retract", engine, functorId);
        if (OtherLiveEnginesByTable(engine) is { } others)
            foreach (var other in others)
            {
                StackDiag("retract-bcast", other, functorId);
                if (PatchDiedFromChainByClause(other, functorId, clause) == 0)
                    // No chain record: that fid's view is rebuilt from the
                    // store so the retracted clause does not survive there.
                    RebuildEngineFidChainView(other, functorId);
            }
        return true;
    }

    /// <summary>Removes the clauses at <paramref name="positions"/> of the
    /// physical list, ascending, or every clause when it is null: one change
    /// of the database, and one sweep. The predicate stays dynamic.</summary>
    internal void RemoveDynamicClauses(Activation engine, int functorId, List<int>? positions)
    {
        var list = _dynStore.PhysicalClauses(functorId);
        if (engine.ImmediateView)
        {
            // ADR-015: a goal at rest in the chain goes on from the clause it
            // rests on to the ones added later, so the chain is not cut.
            if (positions is null)
            {
                positions = new List<int>(list.Count);
                for (int i = 0; i < list.Count; i++)
                    if (!ReferenceEquals(list[i], DynamicClauseStore.Tombstone)) positions.Add(i);
            }
        }
        else if (positions is not null && positions.Count == list.Count - _dynStore.TombstoneCount(functorId))
            positions = null;
        InvalidateDynamicCache(functorId);
        if (!EngineOwnsHostBuffer(engine)) InvalidateLayout(statics: false, "retractall by a non-owner");
        var others = OtherLiveEnginesByTable(engine);
        if (positions is null)
        {
            _dynStore.ClearClauses(functorId);
            RemoveChainClauses(engine, functorId);
            if (others is not null)
                foreach (var other in others)
                    if (!RemoveChainClauses(other, functorId)) RebuildEngineFidChainView(other, functorId);
            return;
        }
        List<Activation>? unseen = null;
        foreach (int at in positions)
        {
            Clause clause = list[at];
            _dynStore.RetireClauseAt(functorId, at);
            PatchDiedFromChainByClause(engine, functorId, clause);
            if (others is null) continue;
            foreach (var other in others)
                if (PatchDiedFromChainByClause(other, functorId, clause) == 0
                    && (unseen is null || !unseen.Contains(other)))
                    (unseen ??= new List<Activation>()).Add(other);
        }
        _dynStore.Settle(functorId);
        TryReclaimDeadDynamicChain(engine, functorId);
        // No chain record: the view is rebuilt from the store.
        if (unseen is not null)
            foreach (var other in unseen) RebuildEngineFidChainView(other, functorId);
    }

    // The chain of the activation's view loses every clause; false when it
    // has none.
    private bool RemoveChainClauses(Activation engine, int functorId)
    {
        if (!AbolishDynamicInChain(engine, functorId)) return false;
        GetChainTable(engine)!.Chains[functorId].NoteSameAsStore(_dynStore.ChangeStamp(functorId));
        return true;
    }

    /// <summary>Minimum number of dead (retracted-but-still-linked)
    /// clauses in a dynamic chain before reclamation kicks in.
    /// Re-threading costs O(live) pointer patches (it does not recompile
    /// anything — see <see cref="GarbageCollectClauses"/>), so this only
    /// amortises the choice-point scan and the patch writes. Every
    /// dispatch between reclaims walks up to this many tombstones — the
    /// real cost for read-heavy churn idioms (Blint's <c>next_char_i</c>
    /// unget buffer is read via <c>call/1</c> dispatch ~105K times per
    /// lint, each walking the tombstones the threshold lets linger).
    /// swept the value on Blint's deterministic opcode count:
    /// 32→29.21M, 16→28.40M, 8→28.02M, 4→27.78M, 2→27.69M. 4 is the
    /// knee — below it the per-fire fixed costs (the CP-stack scan and
    /// the chainAddrs set) buy almost nothing.</summary>
    private const int ReclaimDeadThreshold = 4;

    // Choice points a reclaim attempt may walk per dead clause it waits for.
    // Large: the clauses it leaves linked are walked by every call that is
    // not on a first-argument key.
    private const int ReclaimWalkRatio = 256;

    // The same for the addresses of the chain an attempt put in a set.
    private const int ReclaimSetRatio = 32;

    /// <summary>For a test: the choice points the reclaim attempts walked.</summary>
    internal long ReclaimChoicePointsWalked;

    /// <summary>For a test: after each sweep, the chunks the chain's links
    /// still pass through that hold no live clause, and the most seen. A
    /// retired head stays where the trampoline points, so one is normal.</summary>
    internal bool ChainAudit;
    internal int ChainDeadLinkedMax;

    /// <summary>For a test: after each retract from an indexed predicate, the
    /// dead entries its chain of all clauses still links, and the most seen.</summary>

    private static int DeadChunksLinked(byte[] program, DynChainState chain, int failStub)
    {
        var live = new HashSet<int>();
        for (var e = chain.FirstLive; e is not null; e = e.NextLive) live.Add(e.ChunkAddr);
        int dead = 0, addr = chain.HeadClauseAddr;
        for (int steps = 0; addr >= 0 && addr != failStub && steps < 1_000_000; steps++)
        {
            if (!IsChainInstructionAt(program, addr)) break;
            if (!live.Contains(addr)) dead++;
            addr = Shumway.Core.BytecodeIO.ReadInt32(program, addr + 1);
        }
        return dead;
    }

    /// <summary>number of times the automatic dead-chain
    /// reclamation actually fired across this engine's lifetime.
    /// Deterministic diagnostic for tests; the re-thread itself lives in
    /// the persistent program bytes.</summary>
    public long ChainReclaims { get; private set; }

    /// <summary>physically drops retracted-but-still-linked
    /// clauses from a dynamic predicate's chain by rebuilding
    /// it from the live clauses, but only when no in-progress enumeration
    /// could still need them (ISO logical update view). A clause
    /// retracted while a call is enumerating the predicate must stay
    /// visible to that call; such a call has a choice point whose resume
    /// address (SavedBp) points at a chunk in this chain. So reclamation
    /// is safe exactly when no active choice point resumes into the
    /// chain. A fresh call re-samples the current generation at
    /// enter_dynamic and never sees the dropped clauses.
    ///
    /// <para>dropped the old <c>dead &lt; Entries.Count</c>
    /// gate (a leftover from when reclamation recompiled
    /// the live clauses): it made the steady-state tombstone load scale
    /// with the live clause count, so a busy predicate with ~125 live
    /// entries (Blint's <c>saved_cur_line_i/2</c> save-stack) sat
    /// permanently at ~100 tombstones that every read walked — 1.55M
    /// retry dispatches per lint. The re-thread is O(live) pointer
    /// patches, so the dead count alone is the right trigger.</para></summary>
    /// <summary>Every chunk address this chain owns — live entries, the dead
    /// chunks not yet reclaimed, and the head. Built only when a choice
    /// point's saved BP falls inside the chain's address envelope.</summary>
    /// <summary>How many times the exact chunk-address set had to be built
    /// — the O(clauses) work the envelope exists to avoid. Zero over a drain.</summary>
    internal long ChainAddressSetsBuilt;

    private static HashSet<int> BuildChainAddressSet(DynChainState chain)
    {
        var set = new HashSet<int>();
        foreach (var e in chain.Entries) set.Add(e.ChunkAddr);
        foreach (var (a, _) in chain.DeadChunks) set.Add(a);
        set.Add(chain.HeadClauseAddr);
        // A link still to be re-made leaves an entry in the chain that the
        // lists above may no longer hold: a head that died and that an
        // asserta then put another head in front of. A choice point resting
        // on it is in the chain, and a sweep that missed it took out of the
        // chain the clauses the call had yet to reach.
        foreach (var (_, nextAddr) in chain.PendingBypass)
            if (nextAddr > 0) set.Add(nextAddr - 1);
        return set;
    }

    // Whether a choice point of the activation holds the sweep back: one
    // that resumes at an entry of the chain and has yet to see a clause
    // retracted since the last sweep (ADR-015, unlinking). One that resumes
    // at a live entry and whose view holds none of them loses nothing: the
    // entries the sweep unlinks are ones its check_visible would pass over.
    // Resuming at a dead entry it holds back all the same: unlinked, that
    // entry is no longer the chain's, and a later sweep would not find the
    // choice point there.
    private bool ChoicePointInChain(Activation activation, DynChainState chain,
        int lo, int hi, ref HashSet<int>? chainAddrs, ref int walked, byte[] program)
    {
        foreach (var (stackB, savedBp, arity) in activation.EnumerateChoicePoints())
        {
            walked++;
            if (savedBp < lo || savedBp > hi) continue;
            if (chainAddrs is null)
            {
                ChainAddressSetsBuilt++;
                chainAddrs = BuildChainAddressSet(chain);
            }
            if (!chainAddrs.Contains(savedBp)) continue;
            walked += chain.Entries.Count;
            if (!chain.IsLiveEntryAt(savedBp)
                || chain.HoldsRetiredVisibleAt(activation.ViewGenOf(stackB, arity), program))
                return true;
        }
        return false;
    }

    /// <summary>The sweep of <see cref="GarbageCollectClauses"/> for the
    /// program's own <c>garbage_collect_clauses</c>: not while a goal is
    /// walking the predicate, in this activation or in one suspended on the
    /// same buffer. Its choice point rests on an entry of the chain, and the
    /// sweep would take out of the chain the clauses it has yet to reach.</summary>
    internal int GarbageCollectClausesUnlessWalked(Activation engine, int functorId)
    {
        if (engine.CurrentProgram is null || GetChainTable(engine) is not { } tbl
            || !tbl.Chains.TryGetValue(functorId, out var chain))
            return 0;
        HashSet<int> addresses = BuildChainAddressSet(chain);
        // A clause that came with the source has no chunk: its entry in the
        // chain is where its link is.
        if (chain.SourceBlockEntries > 0)
            foreach (var e in chain.Entries)
                if (e.ChunkAddr < 0 && e.NextOperandAddr > 0) addresses.Add(e.NextOperandAddr - 1);
        if (RestsIn(engine, addresses)) return 0;
        if (ChainPatcher.OthersOnBuffer(engine) is { } others)
            foreach (var other in others)
                if (RestsIn(other, addresses)) return 0;
        return GarbageCollectClauses(engine, functorId);

        static bool RestsIn(Activation activation, HashSet<int> addresses)
        {
            foreach (var (_, savedBp, _) in activation.EnumerateChoicePoints())
                if (addresses.Contains(savedBp)) return true;
            return false;
        }
    }

    private void TryReclaimDeadDynamicChain(Activation engine, int functorId)
    {
        if (engine.CurrentProgram is null) return;
        if (GetChainTable(engine) is not { } tbl
            || !tbl.Chains.TryGetValue(functorId, out var chain)) return;
        // Only the plain trampoline+chain layout. Indexed
        // dynamic predicates use the rebuild-on-mutate
        // fallback and aren't handled here.
        if (chain.HeadClauseAddr < 0 || chain.TrampolineExecuteOperandAddr < 0) return;
        int dead = chain.DeadChunks.Count;
        if (dead < ReclaimDeadThreshold || dead < chain.ReclaimAt) return;
        // A source-block clause (ChunkAddr < 0) isn't individually
        // relocatable — skip reclamation if the chain holds any. Counted as
        // entries come and go: walking for it is O(clauses) on every sweep,
        // which is every fourth retract.
        if (chain.SourceBlockEntries > 0) return;

        // Safety: collect every chunk start address in this chain (live
        // entries + dead chunks + the head). A choice point enumerating
        // the predicate has SavedBp at one of these. If any active CP
        // does, an enumeration is in progress — keep the dead clauses.
        // Reject by the chain's address envelope first: that is one compare
        // per choice point and no allocation. Building the exact set of chunk
        // addresses costs O(clauses) per fire, and the answer is almost always
        // "no choice point is in this chain" -- which was the single biggest
        // cost of a drain. Only a saved BP that lands inside the envelope
        // needs the set, and the envelope is conservative (other predicates'
        // chunks can lie between ours), so the set still decides.
        int lo = chain.MinChunkAddr, hi = chain.MaxChunkAddr;
        if (chain.HeadClauseAddr < lo) lo = chain.HeadClauseAddr;
        if (chain.HeadClauseAddr > hi) hi = chain.HeadClauseAddr;
        HashSet<int>? chainAddrs = null;
        int walked = 0;
        byte[] code = engine.CurrentProgram;
        bool inChain = ChoicePointInChain(engine, chain, lo, hi, ref chainAddrs, ref walked, code);
        // The goal walking the chain may be a suspended activation's: a
        // query nested in another runs on the same buffer.
        if (!inChain && ChainPatcher.OthersOnBuffer(engine) is { } others)
            foreach (var other in others)
                if (ChoicePointInChain(other, chain, lo, hi, ref chainAddrs, ref walked, code))
                {
                    inChain = true;
                    break;
                }
        ReclaimChoicePointsWalked += walked;
        // The next attempt waits for more dead clauses in proportion to the
        // work of this one: the choice points walked, and the addresses put in
        // the set. Under a deep stack, or with a goal that enumerates the
        // clauses it retracts, an attempt per few retracts is quadratic. A
        // shallow stack with nothing in the envelope waits for none.
        chain.ReclaimAt = (inChain ? dead : 0) + walked / ReclaimWalkRatio
            + (chainAddrs?.Count ?? 0) / ReclaimSetRatio;
        if (inChain) return;
        ChainReclaims++;

        // Safe and worthwhile — re-thread the chain through its live
        // entries in place. This keeps the trampoline at its
        // address, so every caller's already-baked Call operand stays
        // valid (rebuilding the trampoline at a new address would orphan
        // them); it only patches the in-chunk <next> links to bypass the
        // dead entries, and drains the dead chunks to the free list for
        // reuse by later assertz/asserta. The "avoid mid-query
        // while another goal iterates this predicate" caveat is exactly
        // the safety condition checked above.
        GarbageCollectClauses(engine, functorId);
           }

    /// <summary>Removes every asserted clause of the given dynamic functor and
    /// drops the functor from the dynamic registry, so subsequent calls raise
    /// "not declared dynamic" rather than fail silently. Mirrors ISO
    /// <c>abolish/1</c>.</summary>
    internal void AbolishDynamic(int functorId) => AbolishDynamic(functorId, keepLayout: false);

    private void AbolishDynamic(int functorId, bool keepLayout)
    {
        DropPendingClauses(functorId);
        _dynStore.RemoveSlot(functorId);
        _dynStore.UnmarkDynamic(functorId);
        _dynStore.Abolished.Add(functorId);
        InvalidateDynamicCache(functorId);
        // Dropping a dynamic functor changes the layout of the dynamic
        // region: the next query lays the program out again. Not when the
        // goal's own chain loses the clauses in place: its trampoline stays,
        // a call finds the predicate abolished, and the functor leaves the
        // layout at the next build made for another reason.
        if (!keepLayout) InvalidatePersistent();
    }

    /// <summary>ADR-015 chunk C step 4 — engine-aware overload that also
    /// patches the <c>died</c> slot of every chain entry in place, so an
    /// already-compiled dispatch in the running program filters all the
    /// abolished clauses out via <c>check_visible</c>.</summary>
    internal void AbolishDynamic(Activation engine, int functorId)
    {
        // In place when the goal runs the program's own buffer: laying the
        // whole program out again for each abolish was the cost of a handler
        // that starts by abolishing its scratch predicates. The sweep frees
        // the clauses.
        bool inPlace = engine.CurrentProgram is not null && EngineOwnsHostBuffer(engine)
            && GetChainTable(engine) is { } table && ReferenceEquals(table, DynChains)
            && table.Chains.ContainsKey(functorId);
        AbolishDynamic(functorId, keepLayout: inPlace);   // bumps _dbGeneration
        AbolishDynamicInChain(engine, functorId);
        // broadcast: suspended engines' dispatch must also
        // stop seeing the abolished clauses when they resume.
        if (OtherLiveEnginesByTable(engine) is { } others)
            foreach (var other in others)
                AbolishDynamicInChain(other, functorId);
    }

    // False when the activation has no chain of the predicate.
    private bool AbolishDynamicInChain(Activation engine, int functorId)
    {
        if (engine.CurrentProgram is null) return false;
        if (GetChainTable(engine) is not { } tbl
            || !tbl.Chains.TryGetValue(functorId, out var chain)) return false;
        var program = engine.CurrentProgram;
        foreach (var entry in chain.Entries)
        {
            // A retired entry is left alone: its retract stamped its death,
            // and its chunk is staged or already freed by a sweep. Freed, its
            // bytes may hold another clause by now, and a stamp would land in
            // that clause's code; staged again, the free list would hand the
            // bytes out twice.
            if (entry.Retired) continue;
            if (entry.DiedOperandAddr > 0
                && entry.DiedOperandAddr + sizeof(long) <= program.Length)
                Shumway.Core.BytecodeIO.WriteInt64(
                    program, entry.DiedOperandAddr, _dbGeneration.Value);
            if (entry.ChunkAddr >= 0)
                chain.DeadChunks.Add((entry.ChunkAddr, entry.ChunkLength));
        }
        chain.ClearEntries();
        // The head chunk stays as the chain's anchor, and its link led to the
        // dead chunks: cut it, so that once they are freed no path runs them.
        // A goal already in the chain holds its own way in (a choice point's
        // alternative), which keeps what it reaches.
        if (chain.HeadClauseAddr >= 0 && chain.HeadClauseAddr + 5 <= program.Length)
        {
            Shumway.Core.BytecodeIO.WriteInt32(program, chain.HeadClauseAddr + 1, engine.DynamicFailStubAddr);
            chain.TailNextAddr = chain.HeadClauseAddr + 1;
        }
        // No retract follows to sweep them, so they are swept here, few as they
        // may be, and under a goal that walks them too: no link of theirs is
        // rewritten, and a clause such a goal reaches is kept until it ends.
        GarbageCollectClauses(engine, functorId);
        return true;
    }

    // ============================================================================
    // Arity save/0,1 + restore/0,1 — dynamic-database snapshots
    // ============================================================================

    /// <summary>The in-memory <c>save/0</c> snapshot: functor id → a copy of
    /// its clause list at save time. Null = no <c>save/0</c> yet — restore
    /// treats that as the empty snapshot (wipes every user dynamic).
    /// Clause objects are immutable ASTs, so sharing them is safe.</summary>
    private Dictionary<int, List<Clause>>? _dbSnapshot;

    /// <summary>Arity save/restore operate on user dynamics only: engine /
    /// library internals (the
    /// prelude's <c>$prelude$…</c> locals) are excluded from both the
    /// snapshot and the restore wipe — wiping them mid-session would corrupt
    /// engine-internal state. User module-local dynamics (mangled
    /// <c>module$name</c>) don't start with <c>$</c> and are included.</summary>
    private static bool IsUserDynamicFid(int fid)
    {
        var (atomId, _) = Shumway.Core.FunctorTable.Lookup(fid);
        string? name = Shumway.Core.AtomTable.GetById(atomId)?.Name;
        return !string.IsNullOrEmpty(name) && name![0] != '$';
    }

    /// <summary>Removes every clause of a dynamic functor while keeping its
    /// <c>:- dynamic</c> declaration (unlike <see cref="AbolishDynamic(int)"/>):
    /// calls fail instead of raising, and a later assert works normally.
    /// Mid-query correct — patches the live chains' <c>died</c> slots (this
    /// engine + suspended siblings) and runs the full invalidation funnel
    /// (caches, IL eviction, the ADR-034 mutated-fids set).</summary>
    internal void ClearDynamicClauses(Activation engine, int functorId, bool keepLayout = false)
    {
        DropPendingClauses(functorId);
        _dynStore.ClearClauses(functorId);
        InvalidateDynamicCache(functorId);
        // A load whose marks wait keeps the layout: the goal's chain loses
        // the clauses in place (ADR-015, clause selection amendment).
        if (!keepLayout) InvalidatePersistent();
        AbolishDynamicInChain(engine, functorId);
        if (OtherLiveEnginesByTable(engine) is { } others)
            foreach (var other in others)
                AbolishDynamicInChain(other, functorId);
    }

    /// <summary><c>save/0</c> — snapshots the user dynamic database (clause
    /// lists) in memory, replacing any previous snapshot.</summary>
    internal void SaveDb() => _dbSnapshot = SnapshotDb();

    private Dictionary<int, List<Clause>> SnapshotDb(Func<int, bool>? held = null)
    {
        held ??= IsUserDynamicFid;
        InstallAllPendingClauses(null);
        var snap = new Dictionary<int, List<Clause>>();
        foreach (var (fid, list) in _dynStore.Slots)
            if (list.Count > 0 && held(fid))
                snap[fid] = new List<Clause>(list);
        return snap;
    }

    // library(arity_compat)'s code worlds: the program's dynamic database of
    // each world but the current one, kept as save/0 keeps its snapshot. The
    // current world's is the database itself.
    private readonly Dictionary<string, Dictionary<int, List<Clause>>> _arityWorlds =
        new(StringComparer.Ordinal);

    /// <summary>A dynamic predicate of the program, not of an engine library:
    /// what a code world holds. A library's (the hash tables of
    /// arity_compat) is data, and stays as it is when the world changes.</summary>
    private static bool IsProgramDynamicFid(int fid)
    {
        if (!IsUserDynamicFid(fid)) return false;
        var (atomId, _) = Shumway.Core.FunctorTable.Lookup(fid);
        string name = Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "";
        int sep = name.IndexOf('$');
        return sep <= 0 || !LibraryBundles.IsEngineLibrary(name.Substring(0, sep));
    }

    /// <summary>Keeps the program's dynamic database as the world
    /// <paramref name="world"/>'s.</summary>
    internal void KeepWorld(string world) => _arityWorlds[world] = SnapshotDb(IsProgramDynamicFid);

    /// <summary>Makes the program's dynamic database the one kept for
    /// <paramref name="world"/>, empty when none was, and forgets the kept one.</summary>
    internal void TakeWorld(Activation engine, string world)
    {
        _arityWorlds.TryGetValue(world, out var kept);
        _arityWorlds.Remove(world);
        RestoreDbFrom(engine, kept, IsProgramDynamicFid);
    }

    internal void DropWorld(string world) => _arityWorlds.Remove(world);

    /// <summary>The dynamic database as a bundle compiled under arity_compat
    /// left it, before its initialization goals: what restore/0 goes back
    /// to when no save/0 was made, as in Arity/Prolog32, where it is the
    /// program's initial state.</summary>
    private Dictionary<int, List<Clause>>? _dbInitial;

    internal void NoteInitialDb() => _dbInitial = SnapshotDb();

    /// <summary><c>restore/0</c> — destructive replace: every user dynamic
    /// predicate keeps the clauses it starts with in common with the last
    /// <c>save/0</c> snapshot, loses the others (declarations survive) and
    /// gets the snapshot's rest. No snapshot = the empty snapshot: the wipe
    /// alone. Statics are never touched.</summary>
    internal void RestoreDb(Activation engine) => RestoreDbFrom(engine, _dbSnapshot ?? _dbInitial);

    private void RestoreDbFrom(Activation engine, Dictionary<int, List<Clause>>? snapshot,
        Func<int, bool>? held = null)
    {
        held ??= IsUserDynamicFid;
        InstallAllPendingClauses(engine);
        // A predicate keeps the clauses it shares with the snapshot from its
        // first on, and loses the rest: wiped and added again, they would
        // leave a goal running in them under arity_compat with no clause to
        // go on to (ADR-015, amendment of 2026-12-07).
        var toClear = new List<int>();
        Dictionary<int, int>? shared = null;
        foreach (var (fid, list) in _dynStore.Slots)
        {
            if (list.Count == 0 || !held(fid)) continue;
            List<Clause>? saved = null;
            snapshot?.TryGetValue(fid, out saved);
            int n = SharedPrefix(list, saved);
            if (n == 0) toClear.Add(fid);
            else (shared ??= new Dictionary<int, int>())[fid] = n;
        }
        foreach (int fid in toClear)
            ClearDynamicClauses(engine, fid);
        if (shared is not null)
            foreach (var (fid, n) in shared)
            {
                var list = _dynStore.PhysicalClauses(fid);
                // A removal may drop the empty slots at the ends and move the
                // others: the index is a hint the removal checks.
                var rest = new Clause[list.Count - n];
                for (int i = 0; i < rest.Length; i++) rest[i] = list[n + i];
                for (int i = rest.Length - 1; i >= 0; i--)
                    RemoveDynamicByReference(engine, fid, rest[i], n + i);
            }

        if (snapshot is null) return;
        // Re-install through the canonical mutation path: the store gets the
        // clause, and the incremental chain append makes the restored state
        // visible to the running query's dispatch (ADR-015 logical update
        // view), exactly as a sequence of assertz would. The snapshot is
        // keyed by fid (not re-derived from the head term) so module-local
        // dynamics whose storage name is mangled restore to the right slot.
        foreach (var (fid, clauses) in snapshot)
        {
            EnsureDynamic(fid);
            int from = 0;
            shared?.TryGetValue(fid, out from);
            for (int i = from; i < clauses.Count; i++)
            {
                var c = clauses[i];
                _dynStore.AppendClause(fid, c);
                InvalidateDynamicCache(fid);
                AppendDynamicClauseIncremental(engine, fid, c);
            }
        }
    }

    private static int SharedPrefix(ClauseList list, List<Clause>? saved)
    {
        if (saved is null) return 0;
        int n = 0, max = Math.Min(list.Count, saved.Count);
        while (n < max && ReferenceEquals(list[n], saved[n])) n++;
        return n;
    }

    private const uint DbSnapshotMagic = 0x53484442;   // "SHDB"
    private const int DbSnapshotVersion = 1;

    /// <summary><c>save(+File)</c> — like <see cref="SaveDb"/> but writes the
    /// snapshot to <paramref name="path"/> (a compact binary: per-predicate
    /// storage name/arity + <see cref="TermCodec"/>-encoded clauses).</summary>
    internal void SaveDbToFile(string path)
    {
        InstallAllPendingClauses(null);
        path = _directory.Resolve(path);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var w = new BinaryWriter(fs, System.Text.Encoding.UTF8);
        var preds = new List<(int Fid, ClauseList Clauses)>();
        foreach (var (fid, list) in _dynStore.Slots)
            if (list.Count > 0 && IsUserDynamicFid(fid))
                preds.Add((fid, list));
        w.Write(DbSnapshotMagic);
        w.Write(DbSnapshotVersion);
        w.Write(preds.Count);
        foreach (var (fid, clauses) in preds)
        {
            var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
            w.Write(Shumway.Core.AtomTable.GetById(atomId)!.Name);
            w.Write(arity);
            w.Write(clauses.Count);
            foreach (var c in clauses)
            {
                byte[] bytes = TermCodec.EncodeClause(c);
                w.Write(bytes.Length);
                w.Write(bytes);
            }
        }
    }

    /// <summary><c>restore(+File)</c> — <see cref="RestoreDb"/> semantics,
    /// with the snapshot read from <paramref name="path"/>. Throws
    /// <see cref="InvalidDataException"/> when the file is not a
    /// <c>save/1</c> snapshot.</summary>
    internal void RestoreDbFromFile(Activation engine, string path)
    {
        path = _directory.Resolve(path);
        var snapshot = new Dictionary<int, List<Clause>>();
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read))
        using (var r = new BinaryReader(fs, System.Text.Encoding.UTF8))
        {
            if (r.ReadUInt32() != DbSnapshotMagic)
                throw new InvalidDataException("not a save/1 snapshot (bad magic)");
            int version = r.ReadInt32();
            if (version != DbSnapshotVersion)
                throw new InvalidDataException($"unsupported snapshot version {version}");
            int predCount = r.ReadInt32();
            for (int p = 0; p < predCount; p++)
            {
                string name = r.ReadString();
                int arity = r.ReadInt32();
                int fid = Shumway.Core.FunctorTable.Intern(
                    Shumway.Core.AtomTable.Intern(name, permanent: true).Id, arity);
                int clauseCount = r.ReadInt32();
                var clauses = new List<Clause>(clauseCount);
                for (int i = 0; i < clauseCount; i++)
                {
                    int len = r.ReadInt32();
                    clauses.Add(TermCodec.DecodeClause(r.ReadBytes(len)));
                }
                snapshot[fid] = clauses;
            }
        }
        RestoreDbFrom(engine, snapshot);
    }

    /// <summary>re-threads <paramref name="functorId"/>'s
    /// chain through only its live entries, bypassing every dead
    /// (retracted or abolished) entry in the running bytecode. The
    /// dead entries' bytecode is left in place (orphaned but
    /// harmless); the win is dispatch speed — future calls walk
    /// O(live) entries instead of O(ever-asserted).
    ///
    /// <para>Safe to call between queries. The design
    /// captures view-gen at goal entry and saves CP <c>NextOperandAddr</c>
    /// values into per-CP state, so in-flight goals that already hold a
    /// CP into a dead entry's <c>retry_me_else</c> address still resume
    /// there correctly — they hit the dead entry's
    /// <c>check_visible</c> which filters by their captured view-gen.
    /// Not while a goal is walking the predicate: its callers test it
    /// (<see cref="TryReclaimDeadDynamicChain"/>,
    /// <see cref="GarbageCollectClausesUnlessWalked"/>).</para>
    /// </summary>
    internal int GarbageCollectClauses(Activation engine, int functorId)
    {
        if (GetChainTable(engine) is not { } tbl
            || !tbl.Chains.TryGetValue(functorId, out var chain)) return 0;
        if (engine.CurrentProgram is null) return 0;
        if (chain.HeadClauseAddr < 0) return 0;
        var program = engine.CurrentProgram;
        int failStub = engine.DynamicFailStubAddr;

        // skip the reclaim when the chain's cached offsets are
        // stale relative to the live buffer (bounds or structural: re-threading
        // through them would write past the array, or splice a wrong <next>
        // into an unrelated instruction → heap corruption surfacing later as an
        // out-of-range cell in a thrown ball). Dead-chunk reclamation is
        // optional; the chain rebuilds cleanly at the next query setup. No
        // InvalidatePersistent (would desync other live chains mid-load).
        if (DynChainStaleIncremental(program, engine.ProgramLength, chain, failStub))
            return 0;

        // The trampoline always points at chain.HeadClauseAddr, which
        // is a try_me_else of stable 9-byte footprint — either the
        // empty stub emitted at consult-time, or an asserta'd clause
        // emitted by with native try_me_else. The GC never
        // touches the trampoline or the head opcode (the alternative
        // would be promoting a non-head retry_me_else to try_me_else,
        // which is safe only when the entry has the
        // 4-Nop-pad — a native 5-byte retry_me_else from assertz has
        // its check_visible at bytes 5-8 and can't be widened in
        // place). Instead, GC re-threads the <next> chain starting
        // from the head: dead entries are skipped by patching the
        // previous live entry's (or the head's) <next> to point at
        // the next live entry's chain-instruction address.
        //
        // If the head itself is dead (retracted from the asserta'd
        // head, or the empty stub that's always "dead"
        // with check_visible(0, 0)), dispatch walks it once, the
        // check_visible filters it, and the GC-patched <next> jumps
        // straight to the first live entry. One extra walk per call;
        // negligible compared to the O(n) walk over n dead entries
        // the GC eliminates.

        // Replay the recorded bypasses, in retirement order: each writes
        // the retired entry's nearest live predecessor's <next> to whatever
        // the retired entry's own <next> holds right now. Reading at replay
        // time rather than capture time is what keeps later mutations
        // coherent -- a chunk appended after the retirement patched exactly
        // that slot, and a bypass replayed earlier in this same loop did
        // too. O(retirements since the last sweep), where the full pass was
        // O(live) to fix a handful.
        foreach (var (prevAddr, nextAddr) in chain.PendingBypass)
        {
            if (prevAddr <= 0 || nextAddr <= 0) continue;
            if (prevAddr + sizeof(int) > program.Length
                || nextAddr + sizeof(int) > program.Length) continue;
            Shumway.Core.BytecodeIO.WriteInt32(program, prevAddr,
                Shumway.Core.BytecodeIO.ReadInt32(program, nextAddr));
        }
        ChainRethreadLinks += chain.PendingBypass.Count;
        chain.PendingBypass.Clear();
        chain.DropSwept();
        if (ChainAudit)
            ChainDeadLinkedMax = Math.Max(ChainDeadLinkedMax,
                DeadChunksLinked(program, chain, engine.DynamicFailStubAddr));
        // The bytecode tail is now the live tail; appends patch through this.
        if (chain.LastLive is { } lastLive && lastLive.NextOperandAddr > 0)
            chain.TailNextAddr = lastLive.NextOperandAddr;
        else if (chain.LiveCount == 0 && chain.HeadClauseAddr >= 0)
            chain.TailNextAddr = chain.HeadClauseAddr + 1;
        // With the links replayed nothing references positions, so this is
        // the safe moment to drop the retired entries -- proportionally, so
        // each pass pays for the retirements that caused it.
        if (chain.RetiredCount * 2 >= chain.Entries.Count) chain.CompactEntries();

        // The bypassed chunks are dropped, their bytes for the free list later
        // asserts reuse, so an engine that retracts and asserts for ever stays
        // bounded. A choice point still in flight (a retract's own, a
        // failure-driven loop's outer one) may resume into one, and a goal that
        // entered one may return into its body: a chunk's bytes, literals and
        // atoms go only once no activation reaches it. Recycling an address a
        // live choice point still references would let a later assertz overwrite
        // a live retry_me_else. The head stays until an asserta puts another in front:
        // the trampoline enters it. Returns the bytes dropped, for diagnostics.
        int reclaimed = 0;
        if (chain.DeadHead is { } was && was.Addr != chain.HeadClauseAddr)
        {
            ChainPatcher.DropChunk(tbl, was.Addr, was.Length, recycle: true);
            reclaimed += was.Length;
            chain.DeadHead = null;
        }
        foreach (var (addr, length) in chain.DeadChunks)
        {
            // A dead head gives back its literals and atoms now, its bytes later.
            bool head = addr == chain.HeadClauseAddr;
            if (head) chain.DeadHead = (addr, length);
            ChainPatcher.DropChunk(tbl, addr, length, recycle: !head);
            reclaimed += length;
        }
        chain.DeadChunks.Clear();
        ChainPatcher.ReleaseUnreached(tbl);
        _literalPools.SweepIfDue();
        return reclaimed;
    }

    /// <summary>Static clauses whose head functor matches
    /// <paramref name="functorId"/>, across every loaded module, in module
    /// then clause order. Used by <c>clause/2</c> as the static half of the
    /// lookup; dynamic clauses come from <see cref="DynamicClausesFor"/>.
    /// One probe of the index of every module's clauses
    /// (<see cref="StaticClausesByHead"/>), built at the first question.
    /// Not keyed on the derivation generation: every load bumps it, which
    /// would rebuild the index from the whole program after each load.</summary>
    internal IReadOnlyList<Clause> StaticClausesFor(int functorId)
    {
        var index = _staticClausesByHead;
        if (index is null)
        {
            StaticClauseIndexBuilds++;
            _staticClausesByHead = index = new StaticClausesByHead(_modules.Values);
        }
        return index.For(functorId);
    }

    /// <summary>Drops every cache built from the module manifests' clause
    /// lists. Called wherever those lists change and the change is not known
    /// to be one module's (<see cref="StaticClausesEdited"/>,
    /// <see cref="StaticClausesAppended"/>).</summary>
    internal void DropStaticClauseCaches()
    {
        TablesSeeProgramChange();
        _staticHeadFunctorsCache = null;
        _staticClausesByHead = null;
        _headParts = null;
        _headsEdited = null;
    }

    // What each module gave the sets of static heads, and how many modules
    // give each head: a module whose clauses were edited takes its part back
    // and gives the new one, at the cost of its own clauses. The whole
    // program is read only when the sets are built.
    private sealed class HeadPart
    {
        public readonly HashSet<int> Heads = new();
        public readonly HashSet<int> NonTerminals = new();
        public bool Global;
    }

    private Dictionary<ModuleManifest, HeadPart>? _headParts;
    private Dictionary<int, int>? _headGivers, _globalHeadGivers, _nonTerminalGivers;
    private HashSet<ModuleManifest>? _headsEdited;

    /// <summary>Times the sets of static heads were taken from every clause
    /// of every module. For tests.</summary>
    internal long StaticHeadSetBuilds;

    private static void Give(Dictionary<int, int> givers, HashSet<int> set, int fid)
    {
        givers.TryGetValue(fid, out int n);
        givers[fid] = n + 1;
        if (n == 0) set.Add(fid);
    }

    private static void TakeBack(Dictionary<int, int> givers, HashSet<int> set, int fid)
    {
        if (!givers.TryGetValue(fid, out int n)) return;
        if (n > 1) givers[fid] = n - 1;
        else
        {
            givers.Remove(fid);
            set.Remove(fid);
        }
    }

    private void GiveHead(HeadPart part, int fid)
    {
        if (!part.Heads.Add(fid)) return;
        Give(_headGivers!, _staticHeadFunctorsCache!, fid);
        if (part.Global) Give(_globalHeadGivers!, _globalStaticHeadFunctorsCache!, fid);
    }

    private void GiveNonTerminal(HeadPart part, int fid)
    {
        if (part.NonTerminals.Add(fid)) Give(_nonTerminalGivers!, _nonTerminalFunctorsCache!, fid);
    }

    private void TakeBack(HeadPart part)
    {
        foreach (int fid in part.Heads)
        {
            TakeBack(_headGivers!, _staticHeadFunctorsCache!, fid);
            if (part.Global) TakeBack(_globalHeadGivers!, _globalStaticHeadFunctorsCache!, fid);
        }
        foreach (int fid in part.NonTerminals) TakeBack(_nonTerminalGivers!, _nonTerminalFunctorsCache!, fid);
    }

    // The heads of manifest's clauses from `from` on, into its part.
    private void GiveClauses(HeadPart part, ModuleManifest manifest, int from)
    {
        int previous = -1;
        for (int i = from; i < manifest.Clauses.Count; i++)
        {
            Clause c = manifest.Clauses[i];
            if (!TryDefinedHeadFid(c, out int hf)) continue;
            // A predicate's clauses mostly come together: its functor goes
            // in once for the run.
            if (hf != previous)
            {
                GiveHead(part, hf);
                previous = hf;
            }
            if (c.Kind == ClauseKind.DcgRule) GiveNonTerminal(part, hf);
        }
    }

    private HeadPart GivePartOf(ModuleManifest manifest)
    {
        var part = new HeadPart { Global = !manifest.IsExportQualified };
        _headParts![manifest] = part;
        GiveClauses(part, manifest, 0);
        // A `:- discontiguous` / `:- multifile` declaration makes the
        // predicate exist even with no clauses of its own.
        foreach (int fid in manifest.DiscontiguousFunctors) GiveHead(part, fid);
        foreach (int fid in manifest.MultifileFunctors) GiveHead(part, fid);
        return part;
    }

    // The modules edited since the sets were last read give their part again.
    // One that is no longer the module of its name only takes its part back.
    private void RefreshEditedHeads()
    {
        var edited = _headsEdited!;
        _headsEdited = null;
        foreach (var manifest in edited)
        {
            if (_headParts!.Remove(manifest, out var old)) TakeBack(old);
            if (_modules.TryGetValue(manifest.Name, out var current) && ReferenceEquals(current, manifest))
                GivePartOf(manifest);
        }
    }

    /// <summary>The clauses or the declarations of <paramref name="manifest"/>
    /// changed otherwise than by an append, or it stopped being the module of
    /// its name: the sets of static heads take its part again the next time
    /// they are read.</summary>
    internal void StaticHeadsEdited(ModuleManifest manifest)
    {
        if (_staticHeadFunctorsCache is null) return;
        (_headsEdited ??= new HashSet<ModuleManifest>()).Add(manifest);
    }

    /// <summary>A load added the clauses of <paramref name="manifest"/> from
    /// <paramref name="from"/> on and changed no other: the set of static
    /// heads and the index of clauses take theirs. Not dropped: the next
    /// question would take them again from every clause of every module, the
    /// program's size per load.</summary>
    internal void StaticClausesAppended(ModuleManifest manifest, int from)
    {
        TablesSeeProgramChange();
        if (_staticClausesByHead is { } index && !index.Extend(manifest, from))
            _staticClausesByHead = null;
        if (_staticHeadFunctorsCache is null) return;
        if (_headParts!.TryGetValue(manifest, out var part)) GiveClauses(part, manifest, from);
        else StaticHeadsEdited(manifest);
    }

    /// <summary>A declaration made <paramref name="fid"/> a predicate of
    /// <paramref name="manifest"/> with no clause of its own
    /// (<c>discontiguous</c>, <c>multifile</c>).</summary>
    internal void StaticDeclared(ModuleManifest manifest, int fid)
    {
        if (_staticHeadFunctorsCache is null) return;
        if (_headParts!.TryGetValue(manifest, out var part)) GiveHead(part, fid);
        else StaticHeadsEdited(manifest);
    }

    /// <summary>A grammar rule in the form it defines. Falls back to the rule
    /// itself when the transform does not yield one ordinary clause (a
    /// malformed body), so listing shows something rather than nothing.</summary>
    internal static Clause TranslatedForListing(Clause clause)
    {
        if (clause.Kind != ClauseKind.DcgRule) return clause;
        try
        {
            var translated = Shumway.Compiler.Parsing.DcgTransform.Apply(
                new[] { clause }, failFast: false);
            if (translated.Count == 1 && translated[0].Kind != ClauseKind.DcgRule)
                return translated[0];
        }
        catch (Shumway.Core.PrologRuntimeException) { }
        return clause;
    }

    /// <summary>The user-defined predicates eligible for <c>listing/0,1</c>:
    /// every static predicate of a user module (never <c>$prelude</c> or
    /// <c>clpfd</c>, and never a builtin) plus every dynamic predicate that
    /// currently holds clauses. Each is flagged dynamic-or-not so listing
    /// can print a <c>:- dynamic</c> header for the dynamic ones.</summary>
    /// <summary>strips the <c>&lt;module&gt;$</c>
    /// prefix that <see cref="ModuleRewrite"/> adds to local
    /// predicates so the listing path can present users with the
    /// name they actually wrote. <c>user$helper</c> →
    /// <c>helper</c>, <c>foo$bar$baz</c> → <c>bar$baz</c> (only
    /// the first prefix segment is removed, so a user predicate
    /// that legitimately contains <c>$</c> survives intact).
    /// Names without a <c>$</c> pass through unchanged.</summary>
    public static string DemangleLocalName(string mangled)
    {
        int sep = mangled.IndexOf('$');
        if (sep <= 0) return mangled;
        return mangled.Substring(sep + 1);
    }

    /// <summary>ADR-035 — the debugger-facing name of a synthesised control-construct helper.
    ///
    /// <para><see cref="Shumway.Compiler.Parsing.MetaTransform"/> rewrites a control construct
    /// into a call to a fresh helper predicate — <c>catch/3</c> becomes <c>'$shum_catchgoal_N'</c>,
    /// <c>\+</c> becomes <c>'$shum_neg_N'</c>, <c>once/1</c> / <c>ignore/1</c> become
    /// <c>'$shum_once_N'</c> / <c>'$shum_ign_N'</c>, a disjunction becomes <c>'$shum_disj_N'</c>. A debugger
    /// stopped on (or showing a frame for) one of these should name the construct the user
    /// wrote, not the internal helper it was lowered to. Given the demangled helper name (and
    /// its helper arity), returns the construct's <c>(Name, Arity)</c>; anything unrecognised is
    /// returned unchanged.</para></summary>
    internal static (string Name, int Arity) DebugConstructName(string demangled, int arity)
    {
        if (GeneratedNames.IsHelperOfKind(demangled, "catchgoal")
            || GeneratedNames.IsHelperOfKind(demangled, "catchrec"))
            return ("catch", 3);
        if (GeneratedNames.IsHelperOfKind(demangled, "neg")) return ("\\+", 1);
        if (GeneratedNames.IsHelperOfKind(demangled, "once")) return ("once", 1);
        if (GeneratedNames.IsHelperOfKind(demangled, "ign")) return ("ignore", 1);
        if (GeneratedNames.IsHelperOfKind(demangled, "cutb")) return ("call", 1);
        // ADR-035 (Camino B) — the all-solutions meta-predicates lower to a $shum_disj /
        // $shum_neg collect loop tagged with their own kind (MetaTransform.NextHelperKind),
        // so they show and stop as the goal the user actually wrote, not a transparent
        // ';'. A genuine user ';'/'->' stays a $shum_disj_N and is rendered transparent.
        if (GeneratedNames.IsHelperOfKind(demangled, "findall")) return ("findall", 3);
        if (GeneratedNames.IsHelperOfKind(demangled, "bagof")) return ("bagof", 3);
        if (GeneratedNames.IsHelperOfKind(demangled, "setof")) return ("setof", 3);
        if (GeneratedNames.IsHelperOfKind(demangled, "forall")) return ("forall", 2);
        if (GeneratedNames.IsHelperOfKind(demangled, "disj")) return (";", 2);
        return (demangled, arity);
    }

    /// <summary>for a source-stripped bundle the engine
    /// has no AST to print, but it does have the
    /// <see cref="Shumway.Compiler.Wam.CompiledPredicate"/>
    /// metadata (arity + clause count) in
    /// <see cref="_precompiledStaticPredicates"/>. Listing falls
    /// back to a comment line so the user at least sees the
    /// predicate exists and how many clauses it has — rather than
    /// the misleading bare <c>true.</c> they'd get otherwise.
    /// Returns <c>null</c> when there is no precompiled record
    /// either (i.e. the predicate genuinely doesn't exist).</summary>
    internal Shumway.Compiler.Wam.CompiledPredicate? PrecompiledRecordFor(int functorId)
    {
        return _precompiledStaticPredicates.TryGetValue(functorId, out var p)
            ? p : null;
    }

    /// <summary>enumerates the AST clauses backing
    /// <paramref name="functorId"/>. Pulls from every user module's
    /// <c>Clauses</c> list (filtering by head functor) for static
    /// predicates, and from <c>_dynStore[fid]</c> for dynamic
    /// ones. The AST retains the original <see cref="VarTerm.Name"/>
    /// the parser captured — listing prints them as the user wrote
    /// them, without a heap round-trip that would replace them with
    /// synthetic <c>_GN</c> names. Those of <paramref name="module"/>, or of
    /// every module when it is null.</summary>
    internal IEnumerable<Shumway.Compiler.Ast.Clause> ClausesForListing(int functorId, string? module = null)
    {
        InstallPendingClauses(null, functorId);
        // The modules whose dynamic predicates are global share one of the name.
        bool shared = module is not null && _dynStore.IsDynamic(functorId) && IsOfModule(functorId, module);
        foreach (var (name, manifest) in _modules)
        {
            if (IsLibraryModule(name)) continue;
            if (module is not null && name != module && !(shared && !manifest.OwnsDynamics)) continue;
            foreach (var c in manifest.InspectableClauses)
            {
                if (TryDefinedHeadFid(c, out int fid) && fid == functorId)
                    yield return TranslatedForListing(c);
            }
        }
        if (_dynStore.TryGetClauses(functorId, out var dyn) && (module is null || IsOfModule(functorId, module)))
            foreach (var c in dyn) yield return c;
    }

    /// <summary>The module whose predicate a goal of <c>user</c> calls by this bare
    /// name, or null when it is none that <c>user</c> defines or imports.</summary>
    internal string? ModuleUserCalls(int bareFid)
    {
        var user = _modules[DefaultModuleName];
        if (_dynStore.IsDynamic(bareFid) || DefinedHeads(DefaultModuleName, user).Contains(bareFid))
            return DefaultModuleName;
        return user.Imports.TryGetValue(bareFid, out string? from) ? from : PublicOwner(bareFid);
    }

    /// <summary>Whether the predicate stored as <paramref name="fid"/> is one of
    /// <paramref name="module"/>'s: by its mangled name, as the bare public it
    /// declares, or as the global dynamic it shares.</summary>
    internal bool IsOfModule(int fid, string module)
    {
        if (TryDemangleModule(fid, out string of, out _)) return of == module;
        if (_dynStore.IsDynamic(fid))
            return !_modules.TryGetValue(module, out var m) || !m.OwnsDynamics;
        return (PublicOwner(fid) ?? DefaultModuleName) == module;
    }

    internal IEnumerable<(int FunctorId, bool IsDynamic)> ListablePredicates()
    {
        var seen = new HashSet<int>();
        foreach (var (name, manifest) in _modules)
        {
            if (IsLibraryModule(name)) continue;
            foreach (var c in manifest.InspectableClauses)
                if (TryDefinedHeadFid(c, out int fid))
                {
                    // A dialect shim consults into `user`, so the module
                    // filter above cannot catch its predicates — the
                    // functor-level prelude set (librarySource consults)
                    // does. They are library surface, not the program's.
                    if (seen.Add(fid) && !IsPreludeFunctor(fid))
                        yield return (fid, false);
                }
        }
        foreach (var (fid, clauses) in _dynStore.Slots)
            if (clauses.Count > 0 && seen.Add(fid)
                && !IsPreludeFunctor(fid))
                yield return (fid, true);
        // source-stripped bundles populate
        // _precompiledStaticPredicates without ever touching
        // manifest.Clauses. Surface those so listing/0 enumerates
        // every user predicate, stripped-source or not. The
        // stripped/in-source-or-not distinction surfaces inside
        // $listing_pred_source which prints a "source stripped"
        // comment when there's no AST to render.
        foreach (var (fid, _) in _precompiledStaticPredicates)
        {
            // Skip prelude / clpfd functors — they get filtered
            // out of normal listing too. We can't tell which
            // module a precompiled fid came from cheaply, so
            // approximate by skipping when the functor's name +
            // arity already appears in either library's
            // PublicFunctors set.
            if (IsLibraryFunctor(fid)) continue;
            if (seen.Add(fid)) yield return (fid, false);
        }
    }

    /// <summary>The libraries the engine itself provides. Their predicates are
    /// not the user's program, so listing skips them the way it skips
    /// builtins.</summary>
    private static readonly string[] LibraryModules =
    {
        Prelude.ModuleName, LibraryBundles.Clpfd, LibraryBundles.Clpr, LibraryBundles.Coroutining,
        LibraryBundles.Reif, LibraryBundles.Arity,
    };

    internal static bool IsLibraryModule(string moduleName)
        => Array.IndexOf(LibraryModules, moduleName) >= 0;

    /// <summary>True when some module declared the functor <c>:- public</c>
    /// (or exports it, the module-scoped spelling of the same intent). ISO's
    /// notion of a public procedure: clause/2 may read its clauses even
    /// though it is static.</summary>
    internal bool IsDeclaredPublic(int fid)
    {
        foreach (var m in _modules.Values)
            if (m.PublicFunctors.Contains(fid) || m.ExportFunctors.Contains(fid))
                return true;
        return false;
    }

    /// <summary>true when the functor belongs to one of those libraries.
    ///
    /// <para>The name test is not redundant with the public-functor test: a
    /// library's local predicates are mangled <c>&lt;module&gt;$&lt;name&gt;</c>
    /// and appear in no PublicFunctors set, so an engine booted from a bundle
    /// with a baked prelude — precompiled records rather than manifest clauses —
    /// would otherwise list every one of them
    /// (<c>$prelude$$member3/3: 2 clauses, source stripped</c>).</para></summary>
    private bool IsLibraryFunctor(int fid)
    {
        foreach (string module in LibraryModules)
            if (_modules.TryGetValue(module, out var m) && m.PublicFunctors.Contains(fid))
                return true;

        var (atomId, _) = FunctorTable.Lookup(fid);
        string name = AtomTable.GetById(atomId)?.Name ?? "";
        foreach (string module in LibraryModules)
            if (name.Length > module.Length
                && name[module.Length] == '$'
                && name.StartsWith(module, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>Snapshot of every static and dynamic functor id across all
    /// loaded modules. Backs the prelude's <c>current_predicate/1</c>
    /// enumeration; the builtin namespace comes from
    /// <see cref="Shumway.Builtins.BuiltinsRegistry.AllRegisteredFunctorIds"/>
    /// separately so the two snapshots can be merged with deduping.</summary>

    internal IEnumerable<int> AllStaticAndDynamicFunctors()
    {
        var seen = new HashSet<int>();
        foreach (int fid in _dynStore.Functors)
            if (!_dynStore.IsImplicitOnly(fid) && seen.Add(fid)) yield return fid;
        foreach (int fid in StaticHeadFunctors())
            if (seen.Add(fid)) yield return fid;
    }

    /// <summary>The functors of the global namespace, which is <c>user</c>'s:
    /// the dynamic store's and the heads of every module that is not
    /// export-qualified. A <c>:- module/2</c> file's predicates are its own,
    /// the private ones and the exported ones alike (ADR-038): another module
    /// reaches an export through its import table, not here.</summary>
    internal IEnumerable<int> GlobalStaticAndDynamicFunctors()
    {
        var seen = new HashSet<int>();
        foreach (int fid in _dynStore.Functors)
            if (!_dynStore.IsImplicitOnly(fid) && seen.Add(fid)) yield return fid;
        foreach (int fid in GlobalStaticHeadFunctors())
            if (seen.Add(fid)) yield return fid;
    }

    private HashSet<int> GlobalStaticHeadFunctors()
    {
        StaticHeadFunctors();
        return _globalStaticHeadFunctorsCache!;
    }

    /// <summary>The set of every static head functor across all modules,
    /// built lazily and kept: a module whose clauses change gives its part
    /// again (<see cref="StaticHeadsEdited"/>), and the set is built from
    /// every module only after a change that is not known to be one
    /// module's (<see cref="DropStaticClauseCaches"/>). Membership is O(1),
    /// for the many <see cref="HasPredicate"/> / <c>predicate_property/2</c>
    /// calls between loads.</summary>
    private HashSet<int> StaticHeadFunctors()
    {
        if (_staticHeadFunctorsCache is { } kept)
        {
            if (_headsEdited is not null) RefreshEditedHeads();
            return kept;
        }
        StaticHeadSetBuilds++;
        _staticHeadFunctorsCache = new HashSet<int>();
        _globalStaticHeadFunctorsCache = new HashSet<int>();
        _nonTerminalFunctorsCache = new HashSet<int>();
        _headGivers = new Dictionary<int, int>();
        _globalHeadGivers = new Dictionary<int, int>();
        _nonTerminalGivers = new Dictionary<int, int>();
        _headParts = new Dictionary<ModuleManifest, HeadPart>();
        _headsEdited = null;
        foreach (var manifest in _modules.Values) GivePartOf(manifest);
        // Not a module's part: these stay whatever a module's clauses do.
        // Source-less bundle entries have no AST to scan — their predicates
        // live in the precompiled set. Without them a FromBundle engine
        // answered predicate_property / ground current_predicate with plain
        // failure for every loaded predicate (its own program included).
        var fixedPart = new HeadPart { Global = true };
        foreach (int fid in _precompiledStaticPredicates.Keys) GiveHead(fixedPart, fid);
        // ADR-075, decision 11: a module of an attached library defines its
        // predicates before its code is in.
        foreach (int fid in PendingAttachedFunctors()) GiveHead(fixedPart, fid);
        return _staticHeadFunctorsCache;
    }

    /// <summary>True when a grammar rule defines this predicate — the
    /// <c>non_terminal</c> property. Shares the static-head scan and its
    /// invalidation.</summary>
    internal bool IsNonTerminalFunctor(int functorId)
    {
        StaticHeadFunctors();
        return _nonTerminalFunctorsCache?.Contains(functorId) == true;
    }

    /// <summary>Functors a `:- discontiguous` / `:- multifile` directive
    /// declared, host-lifetime. The activation holds this instance, not a
    /// copy: Logtalk consults its compiled objects from inside a live query,
    /// so a declaration seen mid-query has to take effect immediately.</summary>
    private readonly HashSet<int> _declaredEmptyFids = new();

    internal HashSet<int> DeclaredEmptyFunctors() => _declaredEmptyFids;

    internal void RecordDeclaredEmpty(HashSet<int>? discontiguous, HashSet<int>? multifile)
    {
        if (discontiguous is not null) _declaredEmptyFids.UnionWith(discontiguous);
        if (multifile is not null) _declaredEmptyFids.UnionWith(multifile);
    }

    /// <summary>True iff <paramref name="functorId"/> is the functor of any
    /// loaded predicate — static, dynamic, or builtin. Backs the
    /// ground-mode case of <c>current_predicate/1</c>.</summary>
    /// <summary>False when no module has a static clause or declaration of
    /// <paramref name="functorId"/>'s head; true may still mean none.</summary>
    internal bool MayHaveStaticClauses(int functorId) => StaticHeadFunctors().Contains(functorId);

    internal bool HasPredicate(int functorId)
    {
        if (Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(functorId, out _))
            return true;
        if (_dynStore.IsDynamic(functorId)) return true;
        return StaticHeadFunctors().Contains(functorId);
    }

    /// <summary>True iff <paramref name="functorId"/> is a predicate of the
    /// global namespace: a builtin, a dynamic of the global store, or a static
    /// one of a module that is not export-qualified. What a module sees when
    /// it neither defines nor imports the name.</summary>
    internal bool HasGlobalPredicate(int functorId)
    {
        if (Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(functorId, out _))
            return true;
        if (_dynStore.IsDynamic(functorId)) return true;
        return GlobalStaticHeadFunctors().Contains(functorId);
    }

    /// <summary>The §7.8 control constructs are callable (call/1 accepts
    /// them) but live in no registry — current_predicate excludes them,
    /// while predicate_property reports them built_in (SWI/SICStus
    /// agree; the Logtalk conformity testers gate on it).</summary>
    internal static bool IsControlConstructFid(int functorId)
    {
        var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(functorId);
        string? n = Shumway.Core.AtomTable.GetById(atomId)?.Name;
        return (arity, n) switch
        {
            (2, "," or ";" or "->" or "*->") => true,
            (1, "\\+") => true,
            (0, "!") => true,
            _ => false,
        };
    }

    /// <summary>Writes into <paramref name="into"/> (room for three) the
    /// property atom ids of <paramref name="functorId"/> as
    /// <c>predicate_property/2</c> enumerates them, and returns how many. An
    /// undefined predicate has none (so <c>predicate_property/2</c> fails for
    /// it). A defined one has exactly one of <c>built_in</c> / <c>dynamic</c> /
    /// <c>static</c> plus <c>defined</c>. Built-in wins over dynamic wins over
    /// static (a builtin can't be redefined; a user predicate is dynamic if it
    /// was declared/asserted so, else static).</summary>
    internal int PredicatePropertyAtomIds(int functorId, Span<int> into)
    {
        bool control = IsControlConstructFid(functorId);
        if (!control && !HasGlobalPredicate(functorId)) return 0;
        bool redefined = _redefinedFunctors.Contains(functorId);
        if (!redefined
            && (control || Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(functorId, out _)
                || _preludeFunctors.Contains(functorId)))
            into[0] = PropertyAtoms.BuiltIn;
        else if (_dynStore.IsDynamic(functorId))
            into[0] = PropertyAtoms.Dynamic;
        else
            into[0] = PropertyAtoms.Static;
        into[1] = PropertyAtoms.Defined;
        if (redefined)
        {
            into[2] = PropertyAtoms.Redefined;
            return 3;
        }
        if (SystemKindOf(functorId) is Shumway.Builtins.PredicateKind.Iso
            or Shumway.Builtins.PredicateKind.Control)
        {
            into[2] = PropertyAtoms.Iso;
            return 3;
        }
        return 2;
    }

    /// <summary>The atoms <c>predicate_property/2</c> answers with.</summary>
    internal static class PropertyAtoms
    {
        public static readonly int BuiltIn = AtomTable.Intern("built_in", permanent: true).Id;
        public static readonly int Dynamic = AtomTable.Intern("dynamic", permanent: true).Id;
        public static readonly int Static = AtomTable.Intern("static", permanent: true).Id;
        public static readonly int Defined = AtomTable.Intern("defined", permanent: true).Id;
        public static readonly int Redefined = AtomTable.Intern("redefined", permanent: true).Id;
        public static readonly int Iso = AtomTable.Intern("iso", permanent: true).Id;
        public static readonly int Exported = AtomTable.Intern("exported", permanent: true).Id;
        public static readonly int Multifile = AtomTable.Intern("multifile", permanent: true).Id;
        public static readonly int NonTerminal = AtomTable.Intern("non_terminal", permanent: true).Id;
    }

    /// <summary>retractall/1 modifiability check: returns <c>true</c> when the
    /// predicate is dynamic, <c>false</c> when it is undefined (retractall is then a
    /// silent no-op — the predicate is left undefined, no dispatch trampoline is
    /// fabricated), and throws <c>permission_error(modify, static_procedure)</c>
    /// for a static procedure or a builtin (you can't retractall those).</summary>
    /// <summary>The §7.12.2.h ball for modifying a static procedure or
    /// builtin, with the Name/Arity indicator riding in the Value slot so
    /// the translated permission_error carries the culprit.</summary>
    /// <summary>The ball for an assert to a dynamic predicate whose clauses
    /// are single-sided rules of a text.</summary>
    internal Shumway.Core.PrologRuntimeException SingleSidedAssertError(int fid)
    {
        string? module = ((Shumway.Core.IModuleNames)this).ModuleOfPredicate(fid, out int bare, out _);
        var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(bare);
        return new Shumway.Core.PrologRuntimeException(
            "permission_error", "assert,procedure",
            (object)new CompoundTerm("/", new Term[]
            {
                new AtomTerm(Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "?"),
                new IntTerm(arity),
            }))
        { Module = module };
    }

    internal Shumway.Core.PrologRuntimeException StaticProcedureError(int fid)
    {
        string? module = ((Shumway.Core.IModuleNames)this).ModuleOfPredicate(fid, out int bare, out _);
        var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(bare);
        return new Shumway.Core.PrologRuntimeException(
            "permission_error", "modify,static_procedure",
            (object)new CompoundTerm("/", new Term[]
            {
                new AtomTerm(Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "?"),
                new IntTerm(arity),
            }))
        { Module = module };
    }

    internal bool IsRetractAllModifiable(int fid)
    {
        if (_dynStore.IsDynamic(fid)) return true;
        if (HasStaticDefinition(fid) || IsClosedSystemPredicate(fid))
            throw StaticProcedureError(fid);
        return false;   // undefined → retractall is a no-op
    }

    /// <summary>abolish/1 modifiability: dynamic → true; builtin or static →
    /// <c>permission_error(modify, static_procedure, Name/Arity)</c> with the
    /// indicator as culprit; undefined → false (abolish is a silent no-op).</summary>
    internal bool IsAbolishModifiable(int fid)
    {
        if (_dynStore.IsDynamic(fid)) return true;
        if (HasStaticDefinition(fid) || IsClosedSystemPredicate(fid))
            throw StaticProcedureError(fid);
        return false;
    }

    internal void EnsureDynamic(int fid)
    {
        if (_dynStore.IsDynamic(fid))
        {
            // An asserted clause makes it a real dynamic: the implicit_dynamic
            // scan's provisional mark (linker-only) is now backed by the
            // database, so it enumerates and its empty chain fails like any
            // declared dynamic.
            _dynStore.ClearImplicitOnly(fid);
            return;
        }

        // implicit_dynamic flag (default true) auto-
        // promotes an undefined predicate on its first assertz/asserta.
        // Matches SWI-Prolog / SICStus / GNU Prolog: in all three, the
        // first assert on a predicate without static clauses creates
        // it as dynamic with no permission_error.
        //
        // Auto-promotion is gated on "the predicate has nowhere else
        // to live" — a registered builtin or a predicate with static
        // clauses still raises permission_error regardless of the
        // flag, matching ISO §7.12.2.h.
        if (_flags.ImplicitDynamic && !HasStaticDefinition(fid) && !IsClosedSystemPredicate(fid))
        {
            _dynStore.MarkDynamic(fid);
            if (!_dynStore.HasClauses(fid))
                _dynStore[fid] = new ClauseList();
            // No derivation bump. Auto-promotion cannot change any static
            // rewrite: the promoted functor has no static clauses, so it was
            // never module-local, and MangleIfLocal leaves its callers bare
            // both before and after (rewrite contexts read the live
            // _dynStore.Functors set anyway). A derivation bump here cleared
            // the whole-program transform + compiled-predicate caches per
            // promotion — during a hook-heavy library load that recompiled
            // every predicate dozens of times. The product needs the new
            // predicate: the next setup takes a new one, unless the goal made
            // its trampoline in the buffer the setup keeps
            // (AdoptGoalTrampolines).
            _autoPromotedSinceSetup.Add(fid);
            return;
        }

        // ISO §7.12.2.h — modifying a static procedure
        // is permission_error(modify, static_procedure, Name/Arity).
        // The Detail string carries the indicator for diagnostic
        // continuity; the translated form lands in the second slot
        // of the permission_error compound through the standard
        // TranslateRuntimeError path (the third "Obj" slot stays as
        // an anonymous variable for now — a richer Term-valued
        // exception payload is queued for later).
        // Detail encodes Operation,ObjectType — TranslateRuntimeError
        // splits and builds the three-arg permission_error compound
        // (the third Obj slot stays as an anonymous variable, since
        // PrologRuntimeException can't carry a Term yet).
        throw StaticProcedureError(fid);
    }

    /// <summary>emits a fresh empty-dynamic trampoline for
    /// <paramref name="fid"/> directly into the engine's live program
    /// buffer mid-query and registers it in
    /// <see cref="Activation.CurrentFunctorAddresses"/>. Called by the
    /// asserta/assertz incremental paths when the
    /// <c>implicit_dynamic</c> flag auto-promoted the predicate after
    /// <see cref="SetupQueryFromTerm"/> ran (so the trampoline that
    /// SetupQueryFromTerm normally builds for every declared dynamic
    /// was never built for this one).
    ///
    /// <para>Replicates the single-clause-dynamic shape
    /// <see cref="Shumway.Compiler.Wam.PredicateCompiler"/> emits for
    /// the <c>head(_) :- fail.</c> stubs <c>EmitEmptyDynamicStubs</c>
    /// injects at query setup: <c>enter_dynamic; execute &lt;chain-
    /// head=6&gt;; try_me_else &lt;fail-stub-addr&gt; arity;
    /// check_visible 0 MAX; CallBuiltin fail/0; Proceed</c>. After
    /// appending the bytecode to <see cref="Activation.CurrentProgram"/>
    /// via <see cref="Activation.AppendCode"/>, the helper:</para>
    /// <list type="bullet">
    /// <item>Patches the body's <c>CallBuiltin</c> call sites (the
    ///   fail stub uses a fixed builtin id, so there's nothing to
    ///   resolve — kept for symmetry with the append
    ///   path).</item>
    /// <item>Adds <paramref name="fid"/> to the engine's address map
    ///   (the underlying dictionary, cast through the
    ///   <see cref="IReadOnlyDictionary{TKey,TValue}"/> facade).</item>
    /// <item>Calls <see cref="PopulateDynChainFor"/> so
    ///   <see cref="_dynChains"/> picks up the trampoline's
    ///   <c>TailNextAddr</c> / <c>HeadClauseAddr</c> /
    ///   <c>TrampolineExecuteOperandAddr</c>, making subsequent
    ///   / in-place assertz / asserta
    ///   extensions work just like declared-dynamic
    ///   predicates.</item>
    /// </list></summary>
    internal Shumway.Compiler.Wam.CompiledPredicate MaterializeDynamicTrampoline(Activation engine, int fid)
    {
        // capture buffer ownership before AppendCode (growth
        // reallocation changes the engine's reference).
        bool ownsHost = EngineOwnsHostBuffer(engine);
        var (atomId, arity) = FunctorTable.Lookup(fid);
        string name = AtomTable.GetById(atomId)?.Name
            ?? throw new InvalidOperationException(
                $"Cannot auto-promote: atom for fid {fid} has no name.");

        // Synthesise `head(_, _, ..., _) :- fail.` — the same shape
        // EmitEmptyDynamicStubs produces at query setup.
        Term head = arity == 0
            ? (Term)new AtomTerm(name)
            : new CompoundTerm(name,
                Enumerable.Range(0, arity).Select(_ => (Term)new VarTerm("_")).ToArray());
        Term stubTerm = new CompoundTerm(":-", new[] { head, (Term)new AtomTerm("fail") });
        var stubClause = new Clause(ClauseKind.Rule, stubTerm,
            Shumway.Compiler.Lexer.SourcePosition.Start);

        // Compile-pipeline parity with the setup path: same transforms
        // (DCG / Meta / Phrase / mode-spec), same ModuleRewrite, same
        // PredicateCompiler with isDynamic=true so the result is a
        // trampoline.
        var transformed = ClausePipeline.Apply(new[] { stubClause }, Modes,
            helperPrefix: GeneratedNames.QueryPrefix);
        var dynCtx = new ModuleRewrite.Context(
            DefaultModuleName, new HashSet<int>(), _dynStore.Functors);
        var rewritten = transformed.Select(c => ModuleRewrite.Rewrite(c, dynCtx)).ToList();

        var predicate = new Shumway.Compiler.Wam.PredicateCompiler
            {
                EmitDebugInfo = _flags.EmitDebugInfo,
                DebugCodegen = _flags.DebugCodegen,
                DebugFileId = _debugFileId,
            }.Compile(
            rewritten,
            _literalPools.Strings, _literalPools.Floats, _literalPools.BigInts,
            isDynamic: true,
            failStubAddr: engine.DynamicFailStubAddr,
            imageLiterals: _literalPools.Images);

        int trampolineAddr = engine.AppendCode(predicate.Bytecode);
        ChainPatcher.NoteCodeUnit(GetOrCreateChainTable(engine), predicate.Bytecode,
            Shumway.Compiler.Wam.CodeAtoms.Of(predicate).Ids);
        // ADR-041 — mid-query trampolines are invisible to the per-query
        // PredicatesByAddress map; register the address→fid here so the
        // dispatch-time clause selector covers live-linked chains too.
        ChainPatcher.GetOrCreateChainTable(engine).TrampolineFids[trampolineAddr] = fid;

        // PredicateCompiler emits the trampoline's execute opcode with
        // a predicate-local target (6); the module-compile path patches
        // that operand to an absolute address during link. The mid-
        // query materialise bypasses ModuleCompiler so we do the same
        // relocation here — every DispatchSite address operand needs
        // its predicate-local value shifted by trampolineAddr.
        foreach (int siteRel in predicate.DispatchSites)
        {
            int operandAbsPos = trampolineAddr + siteRel;
            int predLocalTarget = Shumway.Core.BytecodeIO.ReadInt32(
                engine.CurrentProgram!, operandAbsPos);
            Shumway.Core.BytecodeIO.WriteInt32(
                engine.CurrentProgram!, operandAbsPos,
                trampolineAddr + predLocalTarget);
        }

        // Patch any call-site operands the predicate emitted (the fail
        // body has none, but the path mirrors the append for
        // symmetry / future-proofing against richer auto-promote stubs).
        foreach (var site in predicate.CallSites)
        {
            int operandPos = trampolineAddr + site.OpcodeOffset + 1;
            int target = OutlivingCallTarget(engine, site.CalleeFunctorId);
            Shumway.Core.BytecodeIO.WriteInt32(engine.CurrentProgram!, operandPos, target);
        }

        // Register the trampoline in the address map. SetupQueryFromTerm
        // always assigns a LayeredIntMap (per-query overlay over the shared
        // persistent base); the write lands in this activation's overlay.
        if (engine.CurrentFunctorAddresses is not Shumway.Core.LayeredIntMap<int> mutableMap)
            throw new InvalidOperationException(
                "implicit_dynamic mid-query trampoline materialise: "
                + "CurrentFunctorAddresses is not a mutable Dictionary — "
                + "no auto-promote path available.");
        // A predicate a consult turned dynamic leaves its static entry, which
        // code linked before calls: that entry leads to the trampoline now.
        if (mutableMap.TryGetValue(fid, out int staticEntry))
            RedirectStaticEntry(engine, fid, staticEntry, trampolineAddr);
        mutableMap[fid] = trampolineAddr;

        // Populate _dynChains[fid] manually. We can't use
        // PopulateDynChainFor here because it would associate the
        // stub-clause's check_visible with whichever user clause is
        // already in _dynStore.Slots (host.Assertz appends to
        // _dynamicClauses before calling AppendDynamicClauseIncremental,
        // so by the time MaterializeDynamicTrampoline runs the list
        // already holds the asserted clause). The mismatch would
        // make retract patch the stub's died slot instead of the
        // real clause's, leaving the latter visible.
        //
        // Manual layout: only the trampoline-level offsets matter for
        // incremental append — the chunk emits the real
        // clause's own retry_me_else + check_visible + body and adds
        // a fresh DynChainEntry to chain.Entries pointing at the
        // emitted chunk. So _dynChains[fid].Entries stays empty here.
        var chain = new DynChainState
        {
            TrampolineExecuteOperandAddr = trampolineAddr + 2,
            HeadClauseAddr = trampolineAddr + 6,
            TailNextAddr = trampolineAddr + 7,
        };
        // record into this engine's chain table: the
        // trampoline lives in this engine's buffer.
        GetOrCreateChainTable(engine).Register(fid, chain);

        // Sync the host's persistent program reference — engine.AppendCode
        // may have reallocated the buffer (owner engine); a non-owner
        // engine's trampoline exists only in its own buffer, so force the
        // next setup to rebuild from _dynStore.Functors/_dynamicClauses.
        SyncOrInvalidateAfterMutation(engine, ownsHost);
        if (ownsHost)
            (_goalTrampolines ??= new()).Add((fid, trampolineAddr, predicate, PersistentInvalidations));
        return predicate;
    }

    /// <summary>Trampolines made for dynamic predicates a running goal had no
    /// entry for, and chains of a goal built again. For tests.</summary>
    internal long LiveTrampolinesMade, ChainViewRebuilds;

    /// <summary>Dynamic predicates a running goal's view was compared with
    /// the store for, clause by clause (ReconcileEngineDynamicView).</summary>
    internal long ViewsCompared;

    /// <summary>Times a load read the heads of every clause its module had,
    /// to tell a name it makes local from one the module defined already
    /// (ConsultPipeline.ShadowedCallers).</summary>
    internal long ShadowHeadScans;

    /// <summary>Modules whose clauses a load read for the callers of a
    /// meta-predicate whose template it changed.</summary>
    internal long MetaCallerScans;

    /// <summary>Static entries <see cref="RedirectStaticEntry"/> turned into a
    /// jump to a trampoline. For tests.</summary>
    internal long StaticEntriesRedirected;

    // The entry of fid's own static code, in the buffer of a goal that runs
    // while fid turns dynamic, becomes `execute <trampoline>`. Every predicate
    // entry is >= 5 bytes, and only fresh calls read it (a CP's bp points at a
    // later clause). The code there is fid's own, or the user module's local
    // of that name (the bare name is its alias); an address shared with
    // another predicate (an import, a library's alias) stays. The address keeps
    // naming the static predicate: a CallIl site of it heals to the entry, and
    // the view it was built in never promotes it again (ChangedAfter).
    private void RedirectStaticEntry(Activation engine, int fid, int entry, int trampoline)
    {
        byte[] prog = engine.CurrentProgram!;
        if (entry < 0 || Shumway.Core.CallTarget.IsUnresolved(entry) || Activation.IsResumeMarker(entry)
            || entry + 5 > engine.ProgramLength
            || (Opcode)prog[entry] == Opcode.EnterDynamic
            || engine.HostProgram is not LinkedProgram { Map: { } linked }
            || !linked.TryGetValue(entry, out var old)
            // A dynamic predicate's, which a repair of its chain left as a jump.
            || (Opcode)old.Bytecode[0] == Opcode.EnterDynamic
            || (old.FunctorId != fid && old.FunctorId != MangleFunctor(DefaultModuleName, fid)))
            return;
        prog[entry] = (byte)Opcode.Execute;
        Shumway.Core.BytecodeIO.WriteInt32(prog, entry + 1, trampoline);
        if (EngineOwnsHostBuffer(engine)) NoteStaticCodeGone(entry, entry + 5);
        ForgetCallSitesOf(engine, old.FunctorId);
        // Compiled code of the static predicate, and code that copied its
        // clauses in, leaves new calls.
        InvalidateIlForFunctor(fid);
        IlPromotion.StaticClausesChanged(fid);
        if (old.FunctorId != fid)
        {
            InvalidateIlForFunctor(old.FunctorId);
            IlPromotion.StaticClausesChanged(old.FunctorId);
        }
        StaticEntriesRedirected++;
    }

    // Trampolines a goal made in the host's buffer, with the count of
    // invalidations when it did: the next setup adopts those whose buffer it
    // keeps. And the predicates assert made dynamic since the last setup.
    private List<(int Fid, int Addr, Shumway.Compiler.Wam.CompiledPredicate Pred, long Layout)>? _goalTrampolines;
    private readonly HashSet<int> _autoPromotedSinceSetup = new();

    /// <summary>At a query's setup: the dynamic predicates a goal made in the
    /// buffer this setup keeps join its layout, as <see cref="AdoptDeclaredDynamics"/>
    /// does for an attach, and the product holds them from its next build.
    /// A predicate assert made dynamic that has no trampoline there takes a
    /// new product, which links it.</summary>
    private void AdoptGoalTrampolines()
    {
        var made = _goalTrampolines;
        _goalTrampolines = null;
        var turned = _turnedDynamicAdopted;
        _turnedDynamicAdopted = null;
        var promoted = _autoPromotedSinceSetup.Count > 0 ? new HashSet<int>(_autoPromotedSinceSetup) : null;
        _autoPromotedSinceSetup.Clear();
        bool keep = made is not null && _persistentProgram is not null && _programProduct is not null
            && _persistentAddressesCache is not null && _persistentAddressBaseCache is not null
            && _persistentPredsByAddressCache is not null
            && DebugSession is null && !_flags.EmitDebugInfo && !_flags.DebugCodegen;
        if (keep)
        {
            Dictionary<int, int>? addresses = null, baseMap = null;
            Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? byAddress = null;
            foreach (var (fid, at, pred, layout) in made!)
            {
                // One the layout has keeps its entry, unless a rebuild of its
                // chain left an execute there: the goal's newest trampoline
                // is the entry then.
                // A source local an adopted load turned dynamic is kept too:
                // the callers compiled against its static code reach the
                // trampoline through that code's entry.
                int otherName = -1;
                bool wasStatic = turned is not null && turned.TryGetValue(fid, out otherName);
                if (layout != PersistentInvalidations || !_dynStore.IsDynamic(fid)
                    || (IsSourceLocal(fid) && !wasStatic))
                    continue;
                if (_persistentAddressesCache!.TryGetValue(fid, out int entry)
                    && (Opcode)_persistentProgram![entry] == Opcode.EnterDynamic)
                    continue;
                // New maps only for an activation that reads the ones in use (AdoptLiveLinks).
                bool inUse = MapsInUse;
                addresses ??= inUse ? new Dictionary<int, int>(_persistentAddressesCache) : _persistentAddressesCache;
                baseMap ??= inUse ? new Dictionary<int, int>(_persistentAddressBaseCache!) : _persistentAddressBaseCache!;
                byAddress ??= inUse
                    ? new Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>(_persistentPredsByAddressCache!)
                    : _persistentPredsByAddressCache!;
                // The static code's entry leads here: a tier that asks what
                // is at the entry finds the dynamic predicate, not the clauses
                // it had. Read before the maps take the trampoline's address.
                if (wasStatic)
                    foreach (int name in new[] { fid, otherName })
                        if (_persistentAddressesCache!.TryGetValue(name, out int staticEntry) && staticEntry != at
                            && byAddress.ContainsKey(staticEntry))
                            byAddress[staticEntry] = pred;
                addresses[fid] = at;
                baseMap[fid] = at;
                byAddress[at] = pred;
                _liveDeclaredDynamics.Add(fid);
            }
            if (addresses is not null)
            {
                _persistentAddressesCache = addresses;
                _persistentAddressBaseCache = baseMap;
                _persistentPredsByAddressCache = byAddress;
                GoalTrampolinesAdopted++;
                _persistentLengthAtLink = _persistentLength;
                // The static region's calls to them were linked before they
                // existed: they name them now, as the link of a new product
                // would.
                if (_staticLink is { } link)
                    foreach (var (offset, callee) in link.UnresolvedSites)
                        if (_liveDeclaredDynamics.Contains(callee) && addresses.TryGetValue(callee, out int target)
                            && !StaticSiteGone(_persistentPrefixLength + offset))
                            BytecodeIO.WriteInt32(_persistentProgram!, _persistentPrefixLength + offset + 1, target);
            }
        }
        if (promoted is null) return;
        foreach (int fid in promoted)
            // One abolished in place and asserted again has its trampoline
            // where the product put it.
            if (!_liveDeclaredDynamics.Contains(fid)
                && !(_programProduct is { } held && held.DynamicFunctors.Contains(fid)
                     && DynChains.Chains.ContainsKey(fid)))
            {
                _programStamp++;
                return;
            }
    }

    /// <summary>Setups that adopted trampolines a goal made. For tests.</summary>
    internal long GoalTrampolinesAdopted;

    // A name a module's text defines: its callers are rewritten again once it
    // is dynamic, which a new product does.
    private bool IsSourceLocal(int fid)
    {
        if (_staticRewriteUserLocals?.Contains(fid) == true) return true;
        if (_staticRewriteModuleLocals is { } modules)
            foreach (var locals in modules.Values)
                if (locals.Contains(fid)) return true;
        return false;
    }

    /// <summary>
    /// live-links a batch of newly consulted
    /// static predicates into the running query's code space so a later
    /// goal in the same query can reach them. The static counterpart of
    /// <see cref="AppendDynamicClauseIncremental"/>: a <c>consult/1</c>
    /// issued from inside a live query (Logtalk's
    /// <c>'$lgt_load_prolog_code'</c> during <c>'$lgt_runtime_initialization'</c>)
    /// must make its predicates callable immediately, not only at the next
    /// top-level query.
    ///
    /// <para>Crucially this reuses the same compilation pipeline as
    /// <see cref="SetupQueryFromTerm"/>'s static branch —
    /// <c>MetaWrapperUnfold → ClausePipeline → ModuleRewrite →
    /// ModuleCompiler → Linker</c> — so there is one compilation scheme.
    /// The persistent program is always rebuilt statically at the next
    /// setup; this only appends a transient live-linked copy for the
    /// current query. No second code path.</para>
    ///
    /// <para>The batch links at the live program's end (inside the reserved
    /// persistent→query address gap), resolving external calls against the
    /// live address map. New addresses — plus bare-name aliases, so runtime
    /// meta-calls (<c>call/N</c> resolving through
    /// <see cref="Activation.CurrentFunctorAddresses"/>) reach them — merge into
    /// the map; switch tables append to <see cref="Activation.SwitchTables"/>;
    /// forward references to predicates a later batch defines are re-patched
    /// as those addresses become known.</para>
    /// </summary>
    /// <summary>ADR-015 (clause selection amendment): by module, the predicates
    /// whose compiled code may hold a copy of one of the module's wrappers
    /// (<see cref="MetaWrapperUnfold"/>), by wrapper. A load that changes a
    /// wrapper's clauses links them again. Only grows: a predicate linked
    /// again from its clauses is right with the copy gone too.</summary>
    private readonly Dictionary<string, Dictionary<int, HashSet<int>>> _unfoldedCallers = new();

    internal Dictionary<int, HashSet<int>>? UnfoldedCallersOf(string module)
        => _unfoldedCallers.TryGetValue(module, out var record) ? record : null;

    /// <summary>Unfolds the wrappers of <paramref name="clauses"/>, clauses of
    /// <paramref name="module"/>, recording the predicates that copied each
    /// one in.</summary>
    internal IReadOnlyList<Clause> UnfoldWrappers(string module, IReadOnlyList<Clause> clauses)
    {
        _unfoldedCallers.TryGetValue(module, out var record);
        return MetaWrapperUnfold.Apply(clauses, (caller, name, arity) =>
        {
            if (record is null) _unfoldedCallers[module] = record = new Dictionary<int, HashSet<int>>();
            int wrapper = FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
            if (!record.TryGetValue(wrapper, out var callers)) record[wrapper] = callers = new HashSet<int>();
            callers.Add(ConsultPipeline.HeadFunctorIdOf(caller));
        });
    }

    /// <summary>The batch a live link compiles: a predicate the consult extends
    /// brings the clauses earlier sources gave it, in the manifest's order,
    /// since consult/1 appends. Linked from the new clauses alone, the running
    /// query saw only those, and the next query all of them.</summary>
    private IReadOnlyList<Clause> WithEarlierClauses(
        ModuleManifest manifest, IReadOnlyList<Clause> batch)
    {
        var inBatch = new HashSet<Clause>(ReferenceEqualityComparer.Instance);
        var heads = new List<int>();
        var defined = new HashSet<int>();
        foreach (var c in batch)
        {
            inBatch.Add(c);
            if (c.Kind == ClauseKind.Directive) continue;
            int fid = ConsultPipeline.HeadFunctorIdOf(c);
            if (defined.Add(fid)) heads.Add(fid);
        }
        // By the module's index of heads, not a pass over the module: that
        // is the module's size per load.
        var index = HeadsOf(manifest);
        System.Diagnostics.Debug.Assert(index.IsCurrent(),
            "a module's clause list changed without StaticClausesEdited");
        bool extends = false;
        foreach (int fid in heads)
            if (index.HasClauseOutside(fid, inBatch)) { extends = true; break; }
        if (!extends) return batch;
        var merged = new List<Clause>(batch.Count);
        foreach (var c in batch)
            if (c.Kind == ClauseKind.Directive) merged.Add(c);
        foreach (int fid in heads) index.AppendClausesOf(fid, merged);
        return merged;
    }

    internal void LinkConsultedStaticPredicatesLive(
        Activation engine, IReadOnlyList<Clause> newStaticClauses, string moduleName)
    {
        bool diagLive = Environment.GetEnvironmentVariable("SHUMWAY_UNDEF_DIAG") == "1";
        if (newStaticClauses.Count == 0) return;
        // Only meaningful with a live query in flight: a program buffer, a
        // mutable address map, and a mutable switch-table list. Absent any,
        // the predicates link normally at the next setup.
        if (engine.CurrentProgram is null
            || engine.CurrentFunctorAddresses is not Shumway.Core.LayeredIntMap<int> addrMap
            || engine.SwitchTables is not { } switchTables)
        {
            if (diagLive) Console.Error.WriteLine(
                $"[LIVE-LINK] skip(no-live-query) mod={moduleName} n={newStaticClauses.Count}"
                + $" prog={(engine.CurrentProgram is null ? "null" : "ok")}"
                + $" map={engine.CurrentFunctorAddresses?.GetType().Name ?? "null"}"
                + $" swt={(engine.SwitchTables is null ? "null" : "ok")}");
            return;
        }
        if (!_modules.TryGetValue(moduleName, out var manifest))
        {
            if (diagLive) Console.Error.WriteLine(
                $"[LIVE-LINK] skip(no-manifest) mod={moduleName} n={newStaticClauses.Count}");
            return;
        }
        // capture buffer ownership before AppendCode below.
        bool ownsHost = EngineOwnsHostBuffer(engine);
        // A load whose link the host may adopt (ADR-015, clause selection amendment).
        var deferred = ownsHost && _deferredLoads is { Cancelled: false, Depth: > 0 } loads
            && ReferenceEquals(loads.Engine, engine) ? loads : null;
        newStaticClauses = WithEarlierClauses(manifest, newStaticClauses);

        // --- same transform pipeline as the setup static branch --------
        // ADR-035 — keep the wrapper a real predicate for a debuggable module
        // (see the setup branch: the unfold would erase its stop sites and
        // scatter anonymous control frames over the caller).
        bool opaqueModule = _nonDebuggableModules.Contains(moduleName);
        var unfolded = (_flags.DebugCodegen && !opaqueModule)
            ? newStaticClauses
            : UnfoldWrappers(moduleName, newStaticClauses);
        var transformed = TransformClauses(unfolded, moduleName, EnableInlineIte);
        // Body-call mangling locals: the batch's own head functors, and below
        // the module's other predicates.
        var locals = ComputeLocalFunctors(transformed, manifest.PublicFunctors);
        if (_precompiledModuleLocals.TryGetValue(moduleName, out var bundleLocals))
            locals.UnionWith(bundleLocals);
        // And the module's other predicates, as the setup's rewrite has them:
        // a call to a name the module defines calls the module's own, not an
        // import or a library predicate of that name. Asked of the module's
        // index of heads, not a set of them all made for each file.
        var moduleHeads = HeadsOf(manifest);
        var publics = manifest.PublicFunctors;
        var ctx = NewRewriteContext(moduleName, locals, manifest.Imports, manifest.OwnsDynamics,
            qualifiedResolver: true, scopesOperators: manifest.IsExportQualified,
            alsoLocal: head => moduleHeads.Defines(head) && !publics.Contains(head) && !IsGlobalHookFunctor(head));
        var rewritten = new List<Clause>(transformed.Count);
        foreach (var c in transformed)
            rewritten.Add(ModuleRewrite.Rewrite(c, ctx));

        // --- same ModuleCompiler + Linker as setup ---------------------
        int failStubAddr =
            OpcodeTable.Get(Opcode.Call).Size + OpcodeTable.Get(Opcode.Halt).Size;
        int loadOffset = -1, tableBase = 0, reserved = 0;
        Shumway.Compiler.Wam.Linker.LinkResult link;
        try
        {
            var module = new Shumway.Compiler.Wam.ModuleCompiler
                {
                    EmitDebugInfo = _flags.EmitDebugInfo,
                    DebugCodegen = _flags.DebugCodegen,               // ADR-035
                    DebugFileId = _debugFileId,                      // ADR-035
                    NonDebuggableFunctors = _nonDebuggableFunctors,  // ADR-035
                    ElideRedundantCuts = _flags.ElideRedundantCuts,   // ADR-030
                    ArityArithmeticOf = ArityArithmeticOf,
                }.Compile(
                rewritten, cache: null,
                _literalPools, dynamicFunctors: _dynStore.Functors,
                failStubAddr: failStubAddr);
            (loadOffset, tableBase, reserved) = PlaceLiveLink(engine, module.Predicates, switchTables);
            if (deferred is not null) tableBase = AdoptableTableBase(module.Predicates, switchTables, tableBase);
            link = new Shumway.Compiler.Wam.Linker().Link(
                module.Predicates, loadOffset,
                externalSymbols: new OutlivingSymbols(engine, addrMap),
                switchTableIdBase: tableBase);
            RegisterLateHelpers(module.Predicates);   // cross-activation visibility
        }
        catch (InvalidOperationException ex)
        {
            // A structural issue (e.g. a duplicate head across the batch):
            // never fail the consult — the next top-level setup links the
            // whole module coherently.
            ReturnPlace(engine, loadOffset, reserved);
            if (diagLive) Console.Error.WriteLine(
                $"[LIVE-LINK] skip(compile-throw) mod={moduleName}: {ex.Message}");
            return;
        }

        var source = new VersionSource(moduleName, newStaticClauses);
        var published = PublishLiveLink(engine, link, loadOffset, tableBase, addrMap, switchTables, ownsHost, source);
        if (deferred is { Cancelled: false }) deferred.Publishes.Add(published);
    }

    /// <summary>Gives a running goal what a load did to predicates outside the
    /// clauses it linked, as the next setup lays them out: a predicate
    /// <paramref name="removed"/> from <paramref name="module"/>, or one of
    /// another module the load gave clauses or took them from
    /// (<paramref name="touched"/>, ADR-055), is linked again from the clauses
    /// its module has now; with none left, its entry calls the undefined
    /// predicate.</summary>
    internal void RelinkChangedDefinitionsLive(Activation engine, string module,
        HashSet<int>? removed, Dictionary<string, HashSet<int>>? touched)
    {
        if (removed is not null) RelinkChangedDefinitionsLive(engine, module, removed);
        if (touched is not null)
            foreach (var (target, fids) in touched) RelinkChangedDefinitionsLive(engine, target, fids);
    }

    /// <summary>The public predicates a module's new load does not have, or
    /// keeps to itself: the bare name stops reaching the old ones.</summary>
    internal void UnlinkWithdrawnPublicsLive(Activation engine, IEnumerable<int> withdrawn)
    {
        foreach (int fid in withdrawn)
            if (!_dynStore.IsDynamic(fid)) UnlinkStaticLive(engine, fid);
    }

    private void RelinkChangedDefinitionsLive(Activation engine, string module, HashSet<int> fids)
    {
        if (engine.CurrentProgram is null || engine.CurrentFunctorAddresses is null) return;
        var defined = new HashSet<int>();
        List<Clause>? clauses = null;
        if (_modules.TryGetValue(module, out var manifest))
            foreach (var c in manifest.Clauses)
            {
                if (c.Kind == ClauseKind.Directive) continue;
                int fid = HeadFunctorIdOf(c);
                if (!fids.Contains(fid)) continue;
                defined.Add(fid);
                (clauses ??= new List<Clause>()).Add(c);
            }
        if (clauses is not null) LinkConsultedStaticPredicatesLive(engine, clauses, module);
        foreach (int fid in fids)
        {
            if (defined.Contains(fid)) continue;
            int own = MangleFunctor(module, fid);
            // A dynamic predicate keeps its entry: the store answers for it.
            if (_dynStore.IsDynamic(own) || _dynStore.IsDynamic(fid)) continue;
            UnlinkStaticLive(engine, own);
        }
    }

    /// <summary>A static predicate a load removed, in a goal that runs code
    /// linked before: its entry becomes <c>execute</c> of the undefined
    /// predicate, so a caller reaches what the next query reaches. The
    /// address map keeps naming the entry (a name of the map's base cannot
    /// go), and the chain table marks it, so no resolution of an undefined
    /// call takes it. A later load of the predicate retargets the entry
    /// (<see cref="PublishLiveLink"/>).</summary>
    private void UnlinkStaticLive(Activation engine, int fid)
    {
        byte[]? prog = engine.CurrentProgram;
        if (prog is null || engine.CurrentFunctorAddresses is not { } addrMap
            || !addrMap.TryGetValue(fid, out int entry)
            || entry < 0 || Activation.IsResumeMarker(entry) || entry + 5 > prog.Length)
            return;
        var table = GetOrCreateChainTable(engine);
        prog[entry] = (byte)Opcode.Execute;
        Shumway.Core.BytecodeIO.WriteInt32(prog, entry + 1, Shumway.Core.CallTarget.ForUndefined(fid));
        (table.StableEntries ??= new Dictionary<int, int>())[fid] = entry;
        (table.UnlinkedEntries ??= new HashSet<int>()).Add(entry);
        (table.UnlinkedFids ??= new HashSet<int>()).Add(fid);
        if (EngineOwnsHostBuffer(engine)) NoteStaticCodeGone(entry, entry + 5);
        ForgetCallSitesOf(engine, fid);
        NoteWithdrawnByLoad(engine, entry, fid);
        engine.LiveConsultVisibleFids?.Remove(fid);
        InvalidateIlForFunctor(fid, load: true);
        engine.BumpProgramGeneration();
    }

    /// <summary>True when <paramref name="address"/> is the entry of a static
    /// predicate a load removed from the buffer <paramref name="engine"/>
    /// runs on.</summary>
    internal static bool IsUnlinkedEntry(Activation engine, int address)
        => engine.HostChainTable is DynChainTable { UnlinkedEntries: { } entries }
           && entries.Contains(address);

    /// <summary>Links the predicates an engine library's bundle brought in
    /// while a query runs (use_module/1 called by a goal, or a consult/1 of a
    /// file that imports the library) into that query's code, as
    /// <see cref="LinkConsultedStaticPredicatesLive"/> does for consulted
    /// clauses: otherwise the query's next call into the library is
    /// undefined. Predicates the query already reaches, and dynamic ones
    /// (their trampolines are <see cref="EnsureLiveDynamicTrampolines"/>'s),
    /// are skipped. Answers what it linked, address to predicate, or null
    /// when it linked nothing.</summary>
    internal IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? LinkLoadedPredicatesLive(
        Activation engine, IEnumerable<Shumway.Compiler.Wam.CompiledPredicate> loaded)
    {
        if (engine.CurrentProgram is null
            || engine.CurrentFunctorAddresses is not Shumway.Core.LayeredIntMap<int> addrMap
            || engine.SwitchTables is not { } switchTables)
            return null;
        var preds = new List<Shumway.Compiler.Wam.CompiledPredicate>();
        foreach (var pred in loaded)
        {
            if (_dynStore.IsDynamic(pred.FunctorId)) continue;
            if (addrMap.TryGetValue(pred.FunctorId, out int a)
                && !Shumway.Core.CallTarget.IsUnresolved(a)
                && !IsUnlinkedEntry(engine, a)
                && !IsBareAliasOfUserLocal(addrMap, pred.FunctorId, a))
                continue;
            preds.Add(pred);
        }
        if (preds.Count == 0) return null;
        bool ownsHost = EngineOwnsHostBuffer(engine);
        var (loadOffset, tableBase, reserved) = PlaceLiveLink(engine, preds, switchTables);
        // Code that may stay in the program (AdoptLiveLink) takes its tables
        // past a gap after the dynamic region's.
        if (_captureLivePublish && ownsHost && _staticLink is not null && _dynamicLink is not null)
        {
            int tables = 0;
            foreach (var pred in preds) tables += pred.SwitchTables.Count;
            tableBase = FreeTableRun(switchTables, tables,
                _staticLink.SwitchTables.Count + _dynamicLink.SwitchTables.Count + AdoptedTableGap);
            while (switchTables.Count < tableBase) switchTables.Add(null!);
        }
        Shumway.Compiler.Wam.Linker.LinkResult link;
        try
        {
            link = new Shumway.Compiler.Wam.Linker().Link(
                preds, loadOffset, externalSymbols: new OutlivingSymbols(engine, addrMap),
                switchTableIdBase: tableBase);
        }
        catch (InvalidOperationException)
        {
            // The next top-level setup links the library whole.
            ReturnPlace(engine, loadOffset, reserved);
            return null;
        }
        PublishLiveLink(engine, link, loadOffset, tableBase, addrMap, switchTables, ownsHost);
        return link.PredicatesByAddress;
    }

    /// <summary>Makes the imports a running goal just added callable bare
    /// from that goal's code: each bare name takes the address of the
    /// definition its import names (<c>provider$name</c>), linked by the
    /// load that defined it.</summary>
    internal void LinkImportsLive(Activation engine, IReadOnlyList<(int Fid, string Provider)> imports)
    {
        if (engine.CurrentFunctorAddresses is not Shumway.Core.LayeredIntMap<int> addrMap) return;
        var visible = engine.LiveConsultVisibleFids ??= new HashSet<int>();
        bool any = false;
        foreach (var (fid, provider) in imports)
        {
            if (addrMap.TryGetValue(fid, out int own) && !Shumway.Core.CallTarget.IsUnresolved(own))
                continue;
            var (nameId, arity) = FunctorTable.Lookup(fid);
            int mangled = ModuleQualify.Mangle(
                AtomTable.Intern(provider, permanent: true).Id, nameId, arity);
            if (!addrMap.TryGetValue(mangled, out int a) || Shumway.Core.CallTarget.IsUnresolved(a))
                continue;
            addrMap[fid] = a;
            visible.Add(fid);
            any = true;
            ImportsLinkedLive++;
        }
        if (any) engine.BumpProgramGeneration();
    }

    /// <summary>Imports a running goal was given the address of. For tests.</summary>
    internal long ImportsLinkedLive;

    /// <summary><see cref="LinkImportsLive"/> for the names <c>user</c>
    /// imports from <paramref name="provider"/>, whose definitions a load
    /// just linked: read from the provider's exports, not from every import
    /// of <c>user</c>.</summary>
    internal void LinkUserImportsFromLive(Activation engine, string provider)
    {
        if (!_modules.TryGetValue(DefaultModuleName, out var user) || user.Imports.Count == 0
            || !_modules.TryGetValue(provider, out var source) || source.ExportFunctors.Count == 0)
            return;
        List<(int, string)>? imports = null;
        foreach (int fid in source.ExportFunctors)
            if (user.Imports.TryGetValue(fid, out string? from) && from == provider)
                (imports ??= new List<(int, string)>()).Add((fid, provider));
        if (imports is not null) LinkImportsLive(engine, imports);
    }

    /// <summary>Appends a link made against a live query's address map to
    /// that query's code and publishes its addresses, so the query's
    /// direct calls and meta-calls reach the new predicates.</summary>
    // Where a live link goes: a hole of dropped code it fits, else the end of
    // the buffer, and a run of freed switch-table slots, else the end of the
    // list. The size reserved from the free list, 0 at the end.
    private (int Offset, int TableBase, int Reserved) PlaceLiveLink(Activation engine,
        IReadOnlyList<Shumway.Compiler.Wam.CompiledPredicate> preds, List<Shumway.Core.SwitchTable> switchTables)
    {
        int size = 0, tables = 0;
        foreach (var pred in preds)
        {
            size += pred.Bytecode.Length;
            tables += pred.SwitchTables.Count;
        }
        int at = size > 0
            ? DynamicCodePatcher.TryReuseFreeChunk(GetOrCreateChainTable(engine).FreeChunks, size)
            : -1;
        return (at >= 0 ? at : engine.ProgramLength, FreeTableRun(switchTables, tables), at >= 0 ? size : 0);
    }

    /// <summary>Slots left between the dynamic region's switch tables and
    /// the adopted code's.</summary>
    internal const int AdoptedTableGap = 1024;

    // Code the host may adopt takes its tables past the gap after the dynamic
    // region's.
    private int AdoptableTableBase(IReadOnlyList<Shumway.Compiler.Wam.CompiledPredicate> preds,
        List<Shumway.Core.SwitchTable> switchTables, int placed)
    {
        int tables = 0;
        foreach (var pred in preds) tables += pred.SwitchTables.Count;
        if (tables == 0 || _staticLink is null || _dynamicLink is null) return placed;
        int at = FreeTableRun(switchTables, tables,
            _staticLink.SwitchTables.Count + _dynamicLink.SwitchTables.Count + AdoptedTableGap);
        while (switchTables.Count < at) switchTables.Add(null!);
        return at;
    }

    private static int FreeTableRun(List<Shumway.Core.SwitchTable> tables, int count, int from = 0)
    {
        if (from >= tables.Count) return from;
        if (count == 0) return tables.Count;
        int run = 0;
        for (int i = from; i < tables.Count; i++)
        {
            run = tables[i] is null ? run + 1 : 0;
            if (run == count) return i - count + 1;
        }
        return tables.Count;
    }

    // The bare name of a predicate `user` defines is an alias of user$name
    // (AddBareLocalAliases), not a definition: a library public of that name is
    // the bare definition, as the full setup links it, and the alias's entry is
    // user's code, which must not become a trampoline to the library's. The
    // same for a library whose predicates are user's (_bareLibraryModules).
    private bool IsBareAliasOfUserLocal(Shumway.Core.LayeredIntMap<int> addrMap, int fid, int addr)
    {
        var (nameId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
        if (IsAliasOf(DefaultModuleName)) return true;
        foreach (string module in _bareLibraryModules)
            if (IsAliasOf(module)) return true;
        return false;

        bool IsAliasOf(string module)
        {
            int moduleId = Shumway.Core.AtomTable.Intern(module, permanent: true).Id;
            return addrMap.TryGetValue(Shumway.Core.ModuleQualify.Mangle(moduleId, nameId, arity), out int own)
                && own == addr;
        }
    }

    /// <summary>Whether <paramref name="fid"/> is the bare name of a predicate
    /// of user's at <paramref name="addr"/>, not of a helper.</summary>
    private static bool IsUserLocalAlias(Shumway.Core.LayeredIntMap<int> addrMap, int fid, int addr)
    {
        var (nameId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
        if (Shumway.Core.AtomTable.GetById(nameId)?.Name is not { Length: > 0 } name || name[0] == '$')
            return false;
        int userId = Shumway.Core.AtomTable.Intern(DefaultModuleName, permanent: true).Id;
        return addrMap.TryGetValue(Shumway.Core.ModuleQualify.Mangle(userId, nameId, arity), out int own)
            && own == addr;
    }

    private void ReturnPlace(Activation engine, int offset, int reserved)
    {
        if (reserved > 0)
            DynamicCodePatcher.FreeBytes(GetOrCreateChainTable(engine).FreeChunks, offset, reserved);
    }

    private LivePublish PublishLiveLink(Activation engine, Shumway.Compiler.Wam.Linker.LinkResult link,
        int loadOffset, int tableBase, Shumway.Core.LayeredIntMap<int> addrMap,
        List<Shumway.Core.SwitchTable> switchTables, bool ownsHost, VersionSource? source = null)
    {
        if (loadOffset < engine.ProgramLength)
            Array.Copy(link.Bytecode, 0, engine.CurrentProgram!, loadOffset, link.Bytecode.Length);
        else
            engine.AppendCode(link.Bytecode);
        NoteLiveLinked(engine, link.PredicatesByAddress);
        byte[] prog = engine.CurrentProgram!;
        var table = GetOrCreateChainTable(engine);

        // Merge new addresses + bare-name aliases so both direct calls in
        // later batches and runtime meta-calls resolve the new predicates.
        // A reload redefines a predicate the buffer already runs, and code
        // may have baked its entry: the first reload turns that entry into a
        // trampoline, `execute <new>`, and every later one retargets it. The
        // address map names the trampoline, so whatever bakes an address from
        // it reaches a version only through it, and a version a later reload
        // replaces has no way in. Every predicate entry is >= 5 bytes, and
        // only fresh calls read the entry (a CP's bp points at a later
        // clause, never the entry).
        var visible = engine.LiveConsultVisibleFids ??= new HashSet<int>();
        var stable = table.StableEntries ??= new Dictionary<int, int>();
        var entries = new Dictionary<int, int>(link.Addresses.Count);
        Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? retargeted = null;
        List<int>? replaced = null;
        foreach (var (fid, a) in link.Addresses)
        {
            int entry = a;
            if (stable.TryGetValue(fid, out int stub))
            {
                // The version the entry led to is no predicate's code from
                // here on: the program's map by address drops it.
                (replaced ??= new()).Add(Shumway.Core.BytecodeIO.ReadInt32(prog, stub + 1));
                Shumway.Core.BytecodeIO.WriteInt32(prog, stub + 1, a);
                entry = stub;
                table.UnlinkedEntries?.Remove(stub);
                table.UnlinkedFids?.Remove(fid);
            }
            else if (addrMap.TryGetValue(fid, out int oldAddr)
                && oldAddr != a
                && oldAddr >= 0
                && !Shumway.Core.CallTarget.IsUnresolved(oldAddr)
                && !Activation.IsResumeMarker(oldAddr)
                && oldAddr + 5 <= prog.Length
                && !IsBareAliasOfUserLocal(addrMap, fid, oldAddr))
            {
                prog[oldAddr] = (byte)Opcode.Execute;
                Shumway.Core.BytecodeIO.WriteInt32(prog, oldAddr + 1, a);
                stable[fid] = entry = oldAddr;
            }
            if (entry != a)
            {
                (retargeted ??= new())[entry] = link.PredicatesByAddress[a];
                // Compiled code of the version it replaces leaves new calls
                // too, and with it the wasm builds that jump into it: dropping
                // its delegate alone left a compiled caller on the old clauses.
                IlPromotion.Wasm?.OnStaticChanged(fid);
                InvalidateIlForFunctor(fid, load: true);
            }
            addrMap[fid] = entry;
            entries[fid] = entry;
            visible.Add(fid);
        }
        // The batch's own calls to a predicate with a trampoline go through it
        // too: the linker resolved them to the new entry.
        foreach (var (addr, pred) in link.PredicatesByAddress)
            foreach (var site in pred.CallSites)
                if (stable.TryGetValue(site.CalleeFunctorId, out int stub))
                    Shumway.Core.BytecodeIO.WriteInt32(prog, addr + site.OpcodeOffset + 1, stub);
        // A trampoline's address names the version it leads to.
        if (retargeted is not null && engine.HostProgram is LinkedProgram host)
            host.AddLinked(retargeted);
        ChainPatcher.NoteLinkedVersions(table, link, literals: true, switchTables, tableBase,
            engine.HostProgram as LinkedProgram, source is null ? null : _ => source);
        // Bare-name aliases feed the address map (a meta-call resolves them)
        // and the visibility set (a sentinel baked at the setup resolves to
        // them). Not a predicate of user's: only user's code calls it, and
        // the load links that code again (ADR-015, amendment of 2026-12-03).
        var aliases = new HashSet<int>();
        AddBareLocalAliases(addrMap, entries, recordAdded: aliases);
        foreach (int fid in aliases)
            if (!addrMap.TryGetValue(fid, out int at) || !IsUserLocalAlias(addrMap, fid, at))
                visible.Add(fid);
        for (int i = 0; i < link.SwitchTables.Count; i++)
        {
            if (tableBase + i < switchTables.Count) switchTables[tableBase + i] = link.SwitchTables[i];
            else switchTables.Add(link.SwitchTables[i]);
        }

        // Forward references: record this batch's unresolved sites (baked
        // with the undefined sentinel), then re-patch every accumulated
        // site whose callee is now linked. Absolute operand position =
        // loadOffset + Offset + 1 (skip the Call opcode byte).
        // The list lives on the per-buffer chain table — its positions are
        // offsets into this engine's buffer.
        var unresolved = GetOrCreateChainTable(engine).LiveConsultUnresolved
            ??= new List<(int, int)>();
        foreach (var (off, fid) in link.UnresolvedSites)
            unresolved.Add((loadOffset + off + 1, fid));
        for (int i = unresolved.Count - 1; i >= 0; i--)
        {
            var (absPos, fid) = unresolved[i];
            if (addrMap.TryGetValue(fid, out int resolvedAddr) && !InQueryCode(engine, resolvedAddr)
                && !IsUserLocalAlias(addrMap, fid, resolvedAddr))
            {
                Shumway.Core.BytecodeIO.WriteInt32(prog, absPos, resolvedAddr);
                unresolved.RemoveAt(i);
            }
        }

        // Sync PrologEngine's cached persistent reference (AppendCode may
        // have reallocated; owner engine only — a mid-query consult has
        // typically already invalidated the host buffer, and a non-owner
        // engine's live-link must not clobber a newer buffer reference),
        // push any newly interned literals to the interpreter, and bump
        // the program generation so the dispatch loop refreshes its
        // cached view over the grown buffer.
        SyncOrInvalidateAfterMutation(engine, ownsHost);
        if (ownsHost) _bundleLoader?.LinkCallSitesOf(engine, link.PredicatesByAddress);
        RefreshLiteralPoolsIfChanged(engine);
        engine.BumpProgramGeneration();
        var published = new LivePublish(engine, link, tableBase, entries, retargeted, replaced, source?.Module);
        if (_captureLivePublish) _lastLivePublish = published;
        return published;
    }

    /// <summary>
    /// ensures every dynamic functor that a
    /// mid-query consult declared (<c>:- dynamic</c> / <c>:- multifile</c>)
    /// has a live dynamic trampoline in the running query, materialising an
    /// empty one for any that lacks it and linking its already-routed
    /// clauses. Without this a hook predicate declared then called before
    /// any clause is added (Logtalk's <c>message_hook/4</c>) raises
    /// <c>existence_error</c> instead of failing. A trampoline starts with
    /// <c>enter_dynamic</c>, which the dispatcher's
    /// <c>ResolveTargetMaybeAutoPromoted</c> already resolves through — so
    /// no separate visibility set is needed for dynamics.
    /// <paramref name="materializedOut"/>, when given, receives the address
    /// and the compile of each trampoline this made.
    /// </summary>
    internal void EnsureLiveDynamicTrampolines(Activation engine,
        Dictionary<int, (int Addr, Shumway.Compiler.Wam.CompiledPredicate Pred)>? materializedOut = null,
        HashSet<Clause>? later = null)
    {
        if (engine.CurrentFunctorAddresses is not Shumway.Core.LayeredIntMap<int> addrMap)
            return;
        if (engine.CurrentProgram is null) return;

        // A trampoline the setup (or an earlier mid-query materialise) built
        // starts with enter_dynamic at its address. Anything else — an
        // unresolved sentinel, or no entry at all — means this dynamic
        // functor has no live home yet.
        List<int>? materialized = null;
        foreach (int fid in _dynStore.Functors)
        {
            bool hasTrampoline =
                addrMap.TryGetValue(fid, out int addr)
                && !Shumway.Core.CallTarget.IsUnresolved(addr)
                && addr >= 0 && addr < engine.ProgramLength
                && (Opcode)engine.CurrentProgram![addr] == Opcode.EnterDynamic;
            if (hasTrampoline) continue;
            LiveTrampolinesMade++;
            var trampoline = MaterializeDynamicTrampoline(engine, fid);
            (materialized ??= new List<int>()).Add(fid);
            if (materializedOut is not null && addrMap.TryGetValue(fid, out int at))
                materializedOut[fid] = (at, trampoline);
        }

        // The freshly-materialised trampolines are empty (a fail stub). Any
        // clauses this consult routed into their _dynamicClauses slot
        // no-op'd through AppendDynamicClauseIncremental (no trampoline then)
        // — link them now that a trampoline exists. Core (non-broadcast)
        // on purpose: these clauses already exist in the store, so another
        // live engine either baked them at its setup or received them via
        // the broadcast when they were asserted — re-broadcasting here
        // would duplicate them there.
        if (materialized is not null)
            foreach (int fid in materialized)
                if (_dynStore.TryGetClauses(fid, out var cs))
                    foreach (var c in cs)
                    {
                        // The caller appends it once its callees are linked.
                        if (later?.Contains(c) == true) continue;
                        AppendDynamicClauseIncrementalCore(engine, fid, c);
                    }
    }

    /// <summary>A <c>set_prolog_flag/2</c> a bundle carries, set again as the
    /// runtime builtin sets it. One the loading engine refuses (a flag it does
    /// not know) is reported, and the load goes on.</summary>
    internal void ApplyBundleFlag(ShmoFlagSetting setting)
    {
        var parser = new Shumway.Compiler.Parsing.Parser(
            new Shumway.Compiler.Lexer.Lexer(setting.Value + " ."),
            Shumway.Compiler.Parsing.OperatorTable.Default());
        Term value = parser.ReadClauseTerm();
        try
        {
            MetaBuiltins.ApplySetPrologFlag(this, new AtomTerm(setting.Flag), value, _liveConsultEngine);
        }
        catch (ShumwayPrologException ex)
        {
            Term ball = IsoError.CloseContext(ex.Term, "set_prolog_flag", 2);
            Warn($"Warning: flag of a loaded bundle raised: {setting}: "
                + AstTermRenderer.Render(ball, 999, Operators, quoted: true));
        }
    }

    /// <summary>walks every clause's body looking for
    /// <c>assertz(Head)</c>, <c>asserta(Head)</c>, or <c>assert(Head)</c>
    /// with a literal-callable Head (an atom or a compound), and
    /// auto-declares the corresponding functor as dynamic when it has
    /// no static clauses and isn't already a registered builtin. This
    /// runs at consult time so the next query setup links the
    /// predicate with a real dynamic trampoline; a first-time assertz
    /// at runtime then has somewhere to put the new clause and
    /// subsequent calls dispatch to it.</summary>
    internal void CollectImplicitDynamics(IEnumerable<Clause> clauses, HashSet<int> publicsInSameConsult,
        string? ownerModule, IReadOnlyDictionary<int, string>? textImports, bool seesUserImports)
    {
        var seen = new HashSet<(string? Module, int Fid)>();
        foreach (var c in clauses)
        {
            Term body = c.Kind == ClauseKind.Rule
                ? ((CompoundTerm)c.Term).Args[1]
                : null!;
            if (body is null) continue;
            ScanForAssertHeads(body, seen);
        }
        foreach (var (module, bare) in seen)
        {
            // The key the assert will use: a module that owns its dynamics
            // keys its own (ADR-038, amendment). A module named in the assert
            // that is not loaded yet is created by the assert itself.
            int fid = bare;
            if (module is null)
            {
                // ADR-038 (sixth amendment): through what the text imports, as
                // the assert keys it when it runs.
                string? src = textImports is not null && textImports.TryGetValue(bare, out string? own) ? own
                    : seesUserImports ? ModuleImportSource(DefaultModuleName, bare) : null;
                if (src is not null) fid = ModuleOwnsDynamics(src) ? MangleFunctor(src, bare) : bare;
                else if (ownerModule is not null) fid = MangleFunctor(ownerModule, bare);
            }
            else if (!_modules.TryGetValue(module, out var named)) continue;
            else if (ViewImportSource(module, bare) is { } src)
                fid = ModuleOwnsDynamics(src) ? MangleFunctor(src, bare) : bare;
            else if (named.OwnsDynamics) fid = MangleFunctor(module, bare);
            if (_dynStore.IsDynamic(fid)) continue;
            // A builtin, static clauses, or a precompiled predicate (the
            // baked prelude's false/0 and catch/3): the assert must refuse it.
            if (HasStaticDefinition(fid) || IsClosedSystemPredicate(fid)) continue;
            // Also skip if the same consult is about to define this
            // functor as a public (static) predicate — caught by
            // looking at publics + the about-to-be-added clauses.
            if (publicsInSameConsult.Contains(bare)) continue;
            if (ClausesDefineFunctor(clauses, bare)) continue;
            _dynStore.MarkDynamic(fid);
            // …but only the linker needs to know yet. The predicate is not in
            // the database until something declares or asserts it, so it stays
            // out of current_predicate/1 and calling it goes through the
            // `unknown` flag (§8.8.2.1; GNU, SWI and Scryer all agree).
            _dynStore.ImplicitOnly.Add(fid);
            if (!_dynStore.HasClauses(fid))
                _dynStore[fid] = new ClauseList();
        }
    }

    /// <summary>Collects the heads a clause body asserts, with the module a
    /// qualified one names (null when unqualified). Iterative: the body
    /// it scans is whatever the program wrote, and a frame per conjunct
    /// overflowed the C# stack around a few thousand goals -- which kills the
    /// process, mid-consult, with nothing to report.</summary>
    internal static void ScanForAssertHeads(Term goal, HashSet<(string? Module, int Fid)> sink)
    {
        var pending = new List<Term>(32) { goal };
        while (pending.Count > 0)
        {
            Term next = pending[^1];
            pending.RemoveAt(pending.Count - 1);
            if (next is not CompoundTerm c) continue;
            if ((c.Functor == "assertz" || c.Functor == "asserta" || c.Functor == "assert")
                && c.Args.Length == 1)
            {
                Term arg = c.Args[0];
                string? module = null;
                // M:Clause, (M:Head :- Body) and M:(Head :- Body): the
                // innermost module names the head's.
                while (arg is CompoundTerm { Functor: ":", Args: [AtomTerm qm, var inner] })
                { module = qm.Name; arg = inner; }
                // The clause form (Head :- Body) — peel to Head.
                if (arg is CompoundTerm cl && cl.Functor == ":-" && cl.Args.Length == 2)
                    arg = cl.Args[0];
                while (arg is CompoundTerm { Functor: ":", Args: [AtomTerm hm, var hinner] })
                { module = hm.Name; arg = hinner; }
                if (arg is AtomTerm a)
                    sink.Add((module, FunctorTable.Intern(
                        AtomTable.Intern(a.Name, permanent: true).Id, 0)));
                else if (arg is CompoundTerm cc)
                    sink.Add((module, FunctorTable.Intern(
                        AtomTable.Intern(cc.Functor, permanent: true).Id, cc.Args.Length)));
                continue;
            }
            // Down through control constructs and any compound — a nested
            // `( ... ; assertz(p) ; ... )` should still register p. Pushed
            // right to left so arguments are still visited left to right.
            for (int i = c.Args.Length - 1; i >= 0; i--) pending.Add(c.Args[i]);
        }
    }

    private static bool ClausesDefineFunctor(IEnumerable<Clause> clauses, int fid)
    {
        foreach (var c in clauses)
        {
            if (TryDefinedHeadFid(c, out int cfid) && cfid == fid) return true;
        }
        return false;
    }

    /// <summary>Whether <paramref name="fid"/> has a static definition the
    /// modify guards must protect: a registered builtin, clauses in a module
    /// manifest (live consult), or a bundle's bytecode-only Defined entry —
    /// the case the clause scan cannot see (a linked bundle carries no
    /// clauses, which is how a bundle-booted engine let assertz shadow
    /// length/2).</summary>
    /// <summary>Times the clauses of the modules were read to answer whether
    /// a name has static clauses. For tests.</summary>
    internal long StaticClauseScans;

    private bool HasStaticDefinition(int fid)
        => Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _)
        || _precompiledStaticPredicates.ContainsKey(fid)
        || HasStaticClauses(fid);

    private bool HasStaticClauses(int fid)
    {
        // A modern module's predicate is keyed by its mangled name; the
        // module's static clauses carry the bare head (ADR-038, amendment).
        bool owned = TryDemangleModule(fid, out string module, out int bare) && _modules[module].OwnsDynamics;
        // No module has a clause under the head: the index of clauses by
        // head says so, and the modules' clauses are not read. A name the
        // program gives its first clause with assert is the common case.
        if (StaticClausesFor(owned ? bare : fid).Count == 0) return false;
        StaticClauseScans++;
        if (owned)
        {
            foreach (var c in _modules[module].InspectableClauses)
                if (TryDefinedHeadFid(c, out int cfid) && cfid == bare)
                    return true;
            return false;
        }
        foreach (var manifest in _modules.Values)
        {
            // A global dynamic of the name cannot take over a modern module's
            // own predicate, which it reaches under its mangled name; it does
            // take over a legacy module's, whose calls skip the mangle for a
            // dynamic (ADR-056 point 3, kept for the legacy world).
            if (manifest.OwnsDynamics) continue;
            if (DefinesHead(manifest.Clauses, fid)) return true;
            // A private of a module that runs from bytecode compiled under
            // arity_compat is reached under its mangled name alone: no global
            // dynamic takes it over, and it is not the predicate asked about.
            if (manifest.PrivatesAreApart && !manifest.PublicFunctors.Contains(fid)) continue;
            if (DefinesHead(manifest.ShippedClauses, fid)) return true;
        }
        return false;

        static bool DefinesHead(List<Clause> clauses, int fid)
        {
            foreach (var c in clauses)
                if (TryDefinedHeadFid(c, out int cfid) && cfid == fid) return true;
            return false;
        }
    }

    private static int ExtractHeadFunctorId(Clause clause)
    {
        // A fact kept as the image of its head knows its functor (ADR-063).
        if (clause.HeadImage is not null) return clause.HeadFidMemo - 1;
        Term head = clause.Kind == ClauseKind.Rule
            ? ((CompoundTerm)clause.Term).Args[0]
            : clause.Term;
        return head switch
        {
            // read-through the AST node's cached ids (seeded by
            // TermReader on the assert path) — drops a string-keyed table
            // probe per assert. The lazy intern is transient; ClauseCompiler
            // promotes asserted predicate names permanent when it compiles
            // the clause, and promotion preserves the id.
            AtomTerm a => FunctorTable.Intern(a.ResolveAtomId(), 0),
            CompoundTerm c => c.ResolveFunctorId(),
            // ISO assertz/asserta/retract — a clause head
            // that isn't callable raises type_error(callable, Head);
            // an unbound head raises instantiation_error.
            VarTerm => throw new Shumway.Core.PrologRuntimeException("instantiation_error"),
            _ => throw new Shumway.Core.PrologRuntimeException("type_error", "callable"),
        };
    }

    private static bool TermsStructurallyEqual(Term a, Term b)
    {
        return (a, b) switch
        {
            (AtomTerm ax, AtomTerm bx) => ax.Name == bx.Name,
            (IntTerm ax, IntTerm bx) => ax.Value == bx.Value,
            (BigIntTerm ax, BigIntTerm bx) => ax.Value == bx.Value,
            (FloatTerm ax, FloatTerm bx) => ax.Value == bx.Value,
            (StringTerm ax, StringTerm bx) => ax.Content == bx.Content,
            (VarTerm ax, VarTerm bx) => ax.Name == bx.Name,
            (CompoundTerm ax, CompoundTerm bx) when ax.Functor == bx.Functor
                && ax.Args.Length == bx.Args.Length
                => Enumerable.Range(0, ax.Args.Length)
                    .All(i => TermsStructurallyEqual(ax.Args[i], bx.Args[i])),
            _ => false,
        };
    }

    /// <summary>A rule's transform by module and <see cref="ClausePipeline.VariantKey"/>
    /// (<see cref="TransformClauses"/>), for a rule the transform gave helpers.
    /// Bounded by the distinct rules the engine transformed, as the helper
    /// registry is.</summary>
    private readonly Dictionary<string, (List<Clause> Transformed, int ModesVersion, bool InlineIte, bool Cuts)>
        _ruleTransforms = new();

    /// <summary>The clause pipeline over clauses of one module, the transform
    /// of each rule memoized by its variant key: a rule asserted or consulted
    /// again takes the helper predicates (<c>'$shum_disj_N'</c> and kin) its earlier
    /// variant took, instead of minting fresh ones. A helper's name is a
    /// permanent atom (ADR-003) and the late-helper registry keeps its code for
    /// the engine's life, so this is what keeps an engine that asserts and
    /// retracts the same rules over time bounded by its distinct rules.
    /// Ordered as <see cref="ClausePipeline.Apply"/> orders it: the clauses,
    /// then every helper. Per module, since the registry aliases a helper under
    /// its bare name, which two modules must not share. Not under debug
    /// codegen, where each clause keeps its own stop sites and variable names,
    /// and not for a run with SSU rules, whose no-match trailer is a property
    /// of the run.</summary>
    internal List<Clause> TransformClauses(IReadOnlyList<Clause> clauses, string moduleName, bool inlineIte,
        HashSet<string>? used = null)
    {
        bool cuts = ArityRulesOf(moduleName);
        if (_flags.DebugCodegen || _flags.EmitDebugInfo || HasSsuRule(clauses))
            return ClausePipeline.Apply(clauses, Modes, inlineIte: inlineIte,
                helperIdProvider: NextMetaHelperId, dcgFailFast: !_flags.DebugCodegen,
                cutsReachTheClause: cuts);
        var result = new List<Clause>(clauses.Count);
        List<Clause>? helpers = null;
        List<Clause>? plain = null;   // a run of clauses with no key: facts
        int modesVersion = Modes.Version;
        foreach (var clause in clauses)
        {
            string? key = clause.Kind is ClauseKind.Rule or ClauseKind.DcgRule
                ? ClausePipeline.VariantKey(clause)
                : null;
            if (key is null)
            {
                (plain ??= new List<Clause>()).Add(clause);
                continue;
            }
            if (plain is { Count: > 0 })
            {
                SplitTransformed(ClausePipeline.Apply(plain, Modes, inlineIte: inlineIte,
                    helperIdProvider: NextMetaHelperId, cutsReachTheClause: cuts), plain.Count, result, ref helpers);
                plain.Clear();
            }
            key = moduleName + "\0" + key;
            if (!_ruleTransforms.TryGetValue(key, out var memo)
                || memo.ModesVersion != modesVersion || memo.InlineIte != inlineIte || memo.Cuts != cuts)
            {
                var transformed = ClausePipeline.Apply(new[] { clause }, Modes, inlineIte: inlineIte,
                    helperIdProvider: NextMetaHelperId, cutsReachTheClause: cuts);
                if (transformed.Count <= 1)
                {
                    SplitTransformed(transformed, 1, result, ref helpers);
                    continue;
                }
                _ruleTransforms[key] = memo = (transformed, modesVersion, inlineIte, cuts);
            }
            used?.Add(key);
            SplitTransformed(memo.Transformed, 1, result, ref helpers);
        }
        if (plain is { Count: > 0 })
            SplitTransformed(ClausePipeline.Apply(plain, Modes, inlineIte: inlineIte,
                helperIdProvider: NextMetaHelperId, cutsReachTheClause: cuts), plain.Count, result, ref helpers);
        if (helpers is not null) result.AddRange(helpers);
        return result;
    }

    /// <summary>The helpers of the rules this engine transformed, each with a
    /// name that is the same in every process: its kind, a digest of the rule
    /// that took it (module, place in its file, term, as the memo keys it) and
    /// its place among that rule's helpers. Keyed by the helper's own name,
    /// which carries a number of this engine's counter. A baked wasm module
    /// names such a helper by the first, and an engine that loads it finds
    /// its own helper of the same rule. A rule two files hold at the same
    /// place gives its helpers none.</summary>
    public Dictionary<string, string> PortableHelperNames()
    {
        var digests = new Dictionary<string, int>(_ruleTransforms.Count);
        var rules = new List<(string Digest, List<Clause> Transformed)>(_ruleTransforms.Count);
        foreach (var (key, memo) in _ruleTransforms)
        {
            int module = key.IndexOf('\0') + 1;
            var hash = new PortableDigest();
            hash.Add(key.Substring(0, module));
            hash.Add(ClausePipeline.PortableKey(key.Substring(module)));
            hash.Add(memo.InlineIte ? "\0i" : "\0");
            if (memo.Cuts) hash.Add("c");
            string digest = hash.ToString();
            digests[digest] = digests.TryGetValue(digest, out int seen) ? seen + 1 : 1;
            rules.Add((digest, memo.Transformed));
        }
        var names = new Dictionary<string, string>();
        foreach (var (digest, transformed) in rules)
        {
            if (digests[digest] != 1) continue;
            int ordinal = 0;
            for (int i = 1; i < transformed.Count; i++)
            {
                var (atomId, _) = FunctorTable.Lookup(HeadFunctorIdOf(transformed[i]));
                string name = AtomTable.GetById(atomId)!.Name;
                if (names.ContainsKey(name)) continue;      // the helper's next clause
                int number = name.LastIndexOf('_') + 1;
                names[name] = name.Substring(0, number) + "@" + digest + "." + ordinal++;
            }
        }
        return names;
    }

    // 128 bits, as two FNV-1a passes from different bases: a name two rules
    // shared would bind a module's function to another rule's helper.
    private struct PortableDigest
    {
        private const ulong Prime = 1099511628211UL;
        private ulong _a, _b;
        private bool _started;

        public void Add(string text)
        {
            if (!_started) { _a = 14695981039346656037UL; _b = 0x9E3779B97F4A7C15UL; _started = true; }
            foreach (char c in text)
            {
                _a = (_a ^ c) * Prime;
                _b = (_b ^ (ulong)(c + 0x100)) * Prime;
            }
        }

        public override string ToString()
            => _a.ToString("x16", System.Globalization.CultureInfo.InvariantCulture)
             + _b.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A digest of the clauses a dynamic predicate has, in their
    /// order: the same in every process that holds the same clauses, read
    /// from the same places. A snapshot of the predicate baked into a bundle
    /// (ADR-054) carries the digest of the clauses it was compiled from, and
    /// stands for the predicate only in an engine that gives the same. Null
    /// for a predicate with no clause, or with one no key names.</summary>
    internal string? DynamicClauseDigest(int fid)
    {
        var hash = new PortableDigest();
        int clauses = 0;
        // The order a snapshot compiles them in (BuildDynamicSnapshot).
        foreach (var clause in StaticClausesFor(fid))
            if (!AddClause(clause)) return null;
        foreach (var clause in ClausesInStore(fid))
            if (!AddClause(clause)) return null;
        return clauses == 0 ? null : hash.ToString();

        bool AddClause(Clause clause)
        {
            string? key = ClausePipeline.VariantKey(clause);
            if (key is null) return false;
            hash.Add(ClausePipeline.PortableKey(key));
            hash.Add("\n");
            clauses++;
            return true;
        }
    }

    /// <summary>The memo keys a module's last whole transform took
    /// (<see cref="PruneRuleTransforms"/>).</summary>
    private readonly Dictionary<string, HashSet<string>> _moduleRuleTransformKeys = new();

    /// <summary>Drops the memo entries a module's previous transform took and
    /// this one did not: a reconsult forgets the clauses it replaced, so the
    /// memo stays bounded by the program for consulted code. A rule asserted
    /// at run time has no position and so no key a module's transform takes;
    /// its entry stays, to serve the next assert of the rule.</summary>
    private void PruneRuleTransforms(string moduleName, HashSet<string> used)
    {
        if (_moduleRuleTransformKeys.TryGetValue(moduleName, out var previous))
            foreach (var key in previous)
                if (!used.Contains(key)) _ruleTransforms.Remove(key);
        _moduleRuleTransformKeys[moduleName] = used;
    }

    private static bool HasSsuRule(IReadOnlyList<Clause> clauses)
    {
        for (int i = 0; i < clauses.Count; i++)
            if (clauses[i].Kind == ClauseKind.SsuRule) return true;
        return false;
    }

    // The pipeline's output for n clauses is those n, transformed, then their
    // helpers.
    private static void SplitTransformed(
        List<Clause> transformed, int n, List<Clause> clauses, ref List<Clause>? helpers)
    {
        int split = Math.Min(n, transformed.Count);
        for (int i = 0; i < split; i++) clauses.Add(transformed[i]);
        if (transformed.Count > split)
            (helpers ??= new List<Clause>()).AddRange(transformed.GetRange(split, transformed.Count - split));
    }

    /// <summary>single-clause transform + compile for the runtime
    /// <c>assertz</c> / <c>asserta</c> compile sites. Facts take a fast path that
    /// bypasses the ClausePipeline and ModuleRewrite entirely — each pass is
    /// a verified structural no-op for a fact: DcgTransform rewrites only
    /// <c>DcgRule</c> clauses, MetaTransform and PhraseTransform rewrite
    /// only <c>Rule</c> bodies, and ModuleRewrite leaves the head of a
    /// legacy dynamic predicate bare. The one
    /// pass that can touch a fact is mode specialization (<c>H.</c> →
    /// <c>H :- !.</c> when every declared mode is deterministic), so the
    /// fast path is gated on <c>!Modes.AllModesDeterministic</c>. Returns
    /// <c>null</c> when the transform produced nothing (the pre-427
    /// <c>rewritten.Count == 0</c> guard).</summary>
    // The emitter of an asserted clause's chunk, and
    private BytecodeEmitter? _chunkEmitter;

    // The scratch of an asserted fact's compile: asserts run one at a time.
    private Shumway.Compiler.Wam.FactImageCompiler.Scratch? _factImageScratch;

    internal Shumway.Compiler.Wam.CompiledClause? CompileRuntimeAssertClause(
        Activation engine, int functorId, Clause newClause)
    {
        // ADR-063: a fact kept as the image of its head compiles from the
        // image, without the clause compiler.
        if (newClause.HeadImage is { } image)
            return Shumway.Compiler.Wam.FactImageCompiler.Compile(image, functorId, _literalPools,
                _factImageScratch ??= new Shumway.Compiler.Wam.FactImageCompiler.Scratch());
        Clause toCompile;
        if (newClause.Kind == Shumway.Compiler.Ast.ClauseKind.Fact
            && !Modes.AllModesDeterministic(functorId))
        {
            toCompile = newClause;
        }
        else
        {
            // The context the setup rewrites the predicate's clauses in: a
            // modern module's own, where its clauses reach the module's
            // private predicates, else its seed's or user's, with their locals.
            var ctx = AssertContextFor(functorId);
            // Apply the same transforms the setup path runs. The first
            // transformed clause is the asserted one; any MetaTransform
            // helper clauses (a body catch/3 → '$shum_catchgoal_N'/'$shum_catchrec_N',
            // a nested control construct → '$shum_disj_N', ...) follow it. The
            // setup path keys the same memo under the owner's name, so its
            // re-derivation of the predicate takes these helpers too.
            var transformed = TransformClauses(new[] { newClause }, ctx.ModuleName, inlineIte: false);
            if (transformed.Count == 0) return null;
            toCompile = ModuleRewrite.Rewrite(transformed[0], ctx);
            // the helpers used to be dropped here, leaving the
            // asserted clause's body calling a '$shum_catchgoal_N' that nothing
            // defines until the next query setup regenerates it from the
            // store — an existence_error when the clause runs in the same
            // query it was asserted in (Logtalk's hooked test-file aux
            // registration). Link each helper into the live engine as a
            // single-clause static predicate before the caller patches the
            // asserted clause's call sites against the address map.
            if (transformed.Count > 1)
            {
                LinkRuntimeAssertHelpers(engine, transformed, ctx);
                // The next setup derives these helpers again from the store
                // (they are not stored), which takes a fresh product.
                _programStamp++;
            }
        }
        _assertClauseCompiler ??= new Shumway.Compiler.Wam.ClauseCompiler();
        return _assertClauseCompiler.Compile(
            toCompile,
            _literalPools.Strings, _literalPools.Floats, _literalPools.BigInts);
    }

    /// <summary>Whether <paramref name="addr"/> lies in the code of the query
    /// <paramref name="engine"/> runs: that code is given back when the query
    /// ends (<see cref="ReleaseQueryCode"/>), and the next query lays other
    /// code over it. Code linked while the query runs (an asserted clause, a
    /// helper, a live link, a shadow) outlives the query, so it never calls
    /// an address there (ADR-015, amendment 2026-12-02).</summary>
    internal static bool InQueryCode(Activation engine, int addr)
        => engine.HostProgram is LinkedProgram { QueryEnd: > 0 } query
           && addr >= query.QueryStart && addr < query.QueryEnd;

    /// <summary>What a call site of code that outlives the running query
    /// calls for <paramref name="fid"/>: the activation's address for it, or,
    /// when that lies in the query's code (a setup links the helpers of a
    /// dynamic predicate's new derivation there), a copy that stays
    /// (<see cref="TryMaterializeAssertHelper"/>); the undefined sentinel when
    /// there is neither.</summary>
    internal int OutlivingCallTarget(Activation engine, int fid)
    {
        var addrMap = engine.CurrentFunctorAddresses;
        if (addrMap is null || !addrMap.TryGetValue(fid, out int at))
            return Shumway.Core.CallTarget.ForUndefined(fid);
        if (!InQueryCode(engine, at)) return at;
        int copy = TryMaterializeAssertHelper(engine, fid);
        return copy >= 0 ? copy : Shumway.Core.CallTarget.ForUndefined(fid);
    }

    /// <summary>The activation's address map as a link of code that outlives
    /// the query sees it: without the query's own code, so a call there links
    /// as undefined and resolves at run time through the map of the query
    /// that runs it.</summary>
    private sealed class OutlivingSymbols : IReadOnlyDictionary<int, int>
    {
        private readonly Activation _engine;
        private readonly IReadOnlyDictionary<int, int> _map;

        public OutlivingSymbols(Activation engine, IReadOnlyDictionary<int, int> map)
        {
            _engine = engine;
            _map = map;
        }

        public bool TryGetValue(int key, out int value)
            => _map.TryGetValue(key, out value) && !InQueryCode(_engine, value);

        public bool ContainsKey(int key) => TryGetValue(key, out _);

        public int this[int key]
            => TryGetValue(key, out int value) ? value : throw new KeyNotFoundException();

        public IEnumerable<int> Keys
        {
            get { foreach (var kv in this) yield return kv.Key; }
        }

        public IEnumerable<int> Values
        {
            get { foreach (var kv in this) yield return kv.Value; }
        }

        public int Count
        {
            get
            {
                int n = 0;
                foreach (var _ in this) n++;
                return n;
            }
        }

        public IEnumerator<KeyValuePair<int, int>> GetEnumerator()
        {
            foreach (var kv in _map)
                if (!InQueryCode(_engine, kv.Value)) yield return kv;
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
            => GetEnumerator();
    }

    /// <summary>compiles and live-links the MetaTransform helper
    /// clauses generated while incrementally compiling a runtime-asserted
    /// clause (<paramref name="transformed"/>[1..]). Helpers are grouped by
    /// head functor and each group compiled as one multi-clause static
    /// predicate via <see cref="Shumway.Compiler.Wam.PredicateCompiler"/> —
    /// an if-then-else '$shum_disj_N' has two clauses (the guarded then-branch
    /// and the else-branch) and per-clause compilation registered only the
    /// last one, so `(C -&gt; T ; E)` in a runtime-asserted clause ran the
    /// else unconditionally (Logtalk's type::check "callable(X) failing on
    /// an atom" mystery). Addresses are registered first, call sites
    /// patched in a second pass (a helper may call a later helper from the
    /// same transform). Helpers are deliberately not added to the store —
    /// the next query setup regenerates them from the original clause,
    /// exactly like the setup path always has.</summary>
    private void LinkRuntimeAssertHelpers(
        Activation engine, IReadOnlyList<Clause> transformed, ModuleRewrite.Context ctx)
    {
        if (engine.CurrentProgram is null
            || engine.CurrentFunctorAddresses is not Shumway.Core.LayeredIntMap<int> addrMap)
            return;
        // Group by head fid, preserving clause order within each group.
        Dictionary<int, List<Clause>>? groups = null;
        List<int>? order = null;
        for (int i = 1; i < transformed.Count; i++)
        {
            var rewritten = ModuleRewrite.Rewrite(transformed[i], ctx);
            int fid = HeadFunctorIdOf(rewritten);
            groups ??= new Dictionary<int, List<Clause>>();
            order ??= new List<int>();
            if (!groups.TryGetValue(fid, out var list))
            {
                groups[fid] = list = new List<Clause>();
                order.Add(fid);
            }
            list.Add(rewritten);
        }
        if (groups is null) return;
        var linked = new List<(Shumway.Compiler.Wam.CompiledPredicate Pred, int Addr)>();
        foreach (int fid in order!)
        {
            // A helper the transform memo handed back again (TransformClauses)
            // was linked by an earlier assert of a variant of this rule: into
            // this activation, or into the registry, from which it is linked
            // here as a late helper is. Not the copy a setup linked into the
            // query's code: the clause outlives the query.
            if (addrMap.TryGetValue(fid, out int known) && !Shumway.Core.CallTarget.IsUnresolved(known)
                && !InQueryCode(engine, known))
                continue;
            if (_runtimeAssertHelperPreds.ContainsKey(fid) && TryMaterializeAssertHelper(engine, fid) >= 0)
                continue;
            var pred = new Shumway.Compiler.Wam.PredicateCompiler
                {
                EmitDebugInfo = _flags.EmitDebugInfo,
                DebugCodegen = _flags.DebugCodegen,
                DebugFileId = _debugFileId,
            }.Compile(
                groups[fid],
                _literalPools.Strings, _literalPools.Floats, _literalPools.BigInts,
                isDynamic: false);
            int addr = engine.AppendCode(pred.Bytecode);
            ChainPatcher.NoteCodeUnit(GetOrCreateChainTable(engine), pred.Bytecode, Shumway.Compiler.Wam.CodeAtoms.Of(pred).Ids);
            // Relocate predicate-local dispatch targets (try_me_else /
            // retry_me_else chain operands) to absolute addresses — the
            // mid-query append bypasses ModuleCompiler's link step, same
            // as MaterializeDynamicTrampoline.
            foreach (int siteRel in pred.DispatchSites)
            {
                int operandAbsPos = addr + siteRel;
                int predLocalTarget = Shumway.Core.BytecodeIO.ReadInt32(
                    engine.CurrentProgram!, operandAbsPos);
                Shumway.Core.BytecodeIO.WriteInt32(
                    engine.CurrentProgram!, operandAbsPos, addr + predLocalTarget);
            }
            addrMap[fid] = addr;
            NoteHelperCopy(engine, fid, pred, addr);
            linked.Add((pred, addr));
            // The compiled helper is kept host-side so another live activation
            // can materialize it on demand (see TryMaterializeAssertHelper):
            // the asserted clause is visible to every activation through the
            // shared ADR-015 chains, so its helper must be reachable from
            // every activation too — this map + only this activation's map
            // was the Logtalk-under-promotion existence_error. (Registered via
            // RegisterLateHelpers so the bare alias is covered too.)
            RegisterLateHelpers(new[] { pred });
        }
        foreach (var (pred, addr) in linked)
            foreach (var site in pred.CallSites)
            {
                int operandPos = addr + site.OpcodeOffset + 1;
                int target = OutlivingCallTarget(engine, site.CalleeFunctorId);
                Shumway.Core.BytecodeIO.WriteInt32(engine.CurrentProgram!, operandPos, target);
            }
    }

    /// <summary>MetaTransform helper predicates by head fid — compiled at assert
    /// time (<see cref="LinkRuntimeAssertHelpers"/>) or at a query setup's module
    /// compile — kept so any live activation can link one on demand
    /// (<see cref="TryMaterializeAssertHelper"/>). Grows monotonically (helper ids
    /// are never reused); each entry is a small one-or-two-clause predicate.</summary>
    internal readonly Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>
        _runtimeAssertHelperPreds = new();

    /// <summary>The head fids a dynamic predicate's last derivation produced
    /// (its own and its rule helpers') and the context it was rewritten under.
    /// Kept apart from <see cref="_dynamicRewriteCache"/>, whose entry a
    /// mutation drops: the next setup compares the context the helpers were
    /// compiled under with the one it rewrites them under.</summary>
    private readonly Dictionary<int, (List<int> HeadFids, object LocalsRef, int ModesVersion)>
        _dynamicHelperContext = new();

    /// <summary>Forgets the compiles of a dynamic predicate's rule helpers
    /// when its derivation is redone under a new context: the static cache's
    /// entry and the registry's. The helper keeps its name (TransformClauses
    /// memoizes the transform), but its rewritten body can change with the
    /// context, as when a callee undefined at the last derivation is a
    /// module's own predicate now; the next compile registers the fresh
    /// one.</summary>
    private void DropStaleDynamicHelpers(IReadOnlyList<int> headFids, int dynamicFid)
    {
        List<int>? helpers = null;
        foreach (int fid in headFids)
            if (fid != dynamicFid) (helpers ??= new List<int>()).Add(fid);
        if (helpers is null) return;
        DropStaticCompiledFids(helpers);
        foreach (int fid in helpers) _runtimeAssertHelperPreds.Remove(fid);
    }

    /// <summary>Whether a functor names a helper of a clause
    /// (<c>[mod$]$shum_disj_N</c> and its family, ADR-059's amendment): the
    /// registry filter for <see cref="RegisterLateHelpers"/>. Not a query's
    /// helper: its name is the next query's too, so a registry where the
    /// first compile wins would run a previous query's body under it.</summary>
    internal static bool IsMetaHelperFunctorName(int fid)
    {
        string? name = Shumway.Core.AtomTable.GetById(Shumway.Core.FunctorTable.Lookup(fid).AtomId)?.Name;
        return GeneratedNames.HelperKind(name) is not null && !GeneratedNames.IsOfQuery(name);
    }

    /// <summary>Registers every helper-shaped compiled predicate for on-demand
    /// cross-activation materialization. First compile wins (ids are minted once,
    /// so a fid's bytecode never legitimately changes). Each helper is also
    /// registered under its bare (unmangled) functor, which the recovery goal
    /// of a catch/3 has in a bundle linked before it carried its module: it
    /// normally resolves through the map's bare aliases but must resolve here
    /// too when the asking activation never linked the helper.</summary>
    private void RegisterLateHelpers(
        IEnumerable<Shumway.Compiler.Wam.CompiledPredicate> preds)
    {
        foreach (var p in preds)
        {
            if (_runtimeAssertHelperPreds.ContainsKey(p.FunctorId)
                || !IsMetaHelperFunctorName(p.FunctorId))
                continue;
            _runtimeAssertHelperPreds[p.FunctorId] = p;
            // Kept for the engine's life, to be linked into any activation.
            _literalPools.Pin(p.Bytecode);
            RetainCode(Shumway.Compiler.Wam.CodeAtoms.Of(p).Ids);
            var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(p.FunctorId);
            string? name = Shumway.Core.AtomTable.GetById(atomId)?.Name;
            // The mangled form is '<module>$' + the helper's own '$'-leading
            // name, so the split is the double dollar — found from the end.
            // Splitting at the first '$' misses every module whose own name
            // starts with '$' ('$prelude'): its inline-catch recovery terms
            // then have no bare alias and recovery setup has no address.
            int cut = name?.LastIndexOf('$') ?? -1;
            if (name is not null && cut > 0 && name[cut - 1] == '$'
                && _modules.ContainsKey(name[..(cut - 1)]))
            {
                int bareFid = FunctorTable.Intern(
                    AtomTable.Intern(name[cut..], permanent: true).Id, arity);
                _runtimeAssertHelperPreds.TryAdd(bareFid, p);
            }
        }
    }

    /// <summary>The on-demand half of the ADR-015 visibility story for
    /// runtime-assert helpers. An asserted clause is visible to every live
    /// activation through the shared dynamic chains — but its MetaTransform
    /// helpers (<c>'$shum_disj_N'</c>, <c>'$shum_catchgoal_N'</c>, …) were linked only into
    /// the asserting activation's transient region and address map. A different
    /// activation (the outer query suspended around a nested
    /// consult-with-initialization — the Logtalk load shape) then runs the clause
    /// and calls — or meta-calls, via a findall collect-loop goal term — a helper
    /// its own map has never heard of. This materializes the compiled helper into
    /// the asking activation, exactly like <see cref="MaterializeDynamicTrampoline"/>
    /// does for freshly-promoted dynamics: append, relocate dispatch sites,
    /// register, patch call sites (materializing callee helpers recursively —
    /// registration-before-patch makes self/mutual recursion converge). Returns
    /// the linked address, or -1 when the fid is not a known assert helper.</summary>
    private static bool IsHelperName(int fid)
        => AtomTable.GetById(FunctorTable.Lookup(fid).AtomId)?.Name
            .Contains(GeneratedNames.Prefix, StringComparison.Ordinal) == true;

    internal int TryMaterializeAssertHelper(Activation engine, int fid)
    {
        // A predicate a load removed: the rewrite caches still hold it until
        // the next setup.
        if (engine.HostChainTable is DynChainTable { UnlinkedFids: { } unlinked } && unlinked.Contains(fid))
            return -1;
        if (!_runtimeAssertHelperPreds.TryGetValue(fid, out var pred))
        {
            // Not an assert-time helper: a SETUP-minted one (the derivation of a
            // nested query recompiled a mutated dynamic — or regenerated the
            // statics — while this activation was suspended; its helpers were
            // linked into that setup's regions only). Their ASTs are in the
            // rewrite caches; compile the requested one on demand and memoize.
            List<Clause>? clauses = null;
            // Only a helper is looked for among the dynamic predicates, and a
            // helper has the engine's prefix in its name: a call to any other
            // undefined name must not read a head for each clause of the store.
            if (IsHelperName(fid))
                foreach (var entry in _dynamicRewriteCache.Values)
                {
                    for (int i = 0; i < entry.HeadFids.Count; i++)
                        if (entry.HeadFids[i] == fid)
                            (clauses ??= new List<Clause>()).Add(entry.Clauses[i]);
                    if (clauses is not null) break;
                }
            if (clauses is null && _staticRewriteHeadFids is { } sh && sh.Contains(fid)
                && _staticRewriteClauses is { } sc)
            {
                foreach (var c in sc)
                    if (HeadFunctorIdOf(c) == fid)
                        (clauses ??= new List<Clause>()).Add(c);
            }
            if (clauses is null) return -1;
            pred = new Shumway.Compiler.Wam.PredicateCompiler
                {
                    EmitDebugInfo = _flags.EmitDebugInfo,
                    DebugCodegen = _flags.DebugCodegen,
                    DebugFileId = _debugFileId,
                }.Compile(
                clauses,
                _literalPools.Strings, _literalPools.Floats, _literalPools.BigInts,
                isDynamic: false);
            _runtimeAssertHelperPreds[fid] = pred;
            _literalPools.Pin(pred.Bytecode);
            RetainCode(Shumway.Compiler.Wam.CodeAtoms.Of(pred).Ids);
        }
        if (engine.CurrentProgram is null
            || engine.CurrentFunctorAddresses is not Shumway.Core.LayeredIntMap<int> addrMap)
            return -1;
        if (addrMap.TryGetValue(fid, out int existing)
            && !Shumway.Core.CallTarget.IsUnresolved(existing)
            && !Activation.IsResumeMarker(existing)
            && !InQueryCode(engine, existing))
            return existing;
        // A copy an earlier query left in this buffer, of this compile.
        if (GetChainTable(engine)?.HelperCopies is { } copies
            && copies.TryGetValue(fid, out var copy)
            && ReferenceEquals(copy.Pred, pred))
        {
            addrMap[fid] = copy.Addr;
            return copy.Addr;
        }

        int addr = engine.AppendCode(pred.Bytecode);
        ChainPatcher.NoteCodeUnit(GetOrCreateChainTable(engine), pred.Bytecode, Shumway.Compiler.Wam.CodeAtoms.Of(pred).Ids);
        foreach (int siteRel in pred.DispatchSites)
        {
            int operandAbsPos = addr + siteRel;
            int predLocalTarget = Shumway.Core.BytecodeIO.ReadInt32(
                engine.CurrentProgram!, operandAbsPos);
            Shumway.Core.BytecodeIO.WriteInt32(
                engine.CurrentProgram!, operandAbsPos, addr + predLocalTarget);
        }
        addrMap[fid] = addr;   // before call-site patching: self-recursion lands here
        NoteHelperCopy(engine, fid, pred, addr);
        foreach (var site in pred.CallSites)
        {
            if (!addrMap.TryGetValue(site.CalleeFunctorId, out int target)
                || Shumway.Core.CallTarget.IsUnresolved(target)
                || InQueryCode(engine, target))
            {
                int mat = TryMaterializeAssertHelper(engine, site.CalleeFunctorId);
                target = mat >= 0
                    ? mat
                    : Shumway.Core.CallTarget.ForUndefined(site.CalleeFunctorId);
            }
            Shumway.Core.BytecodeIO.WriteInt32(
                engine.CurrentProgram!, addr + site.OpcodeOffset + 1, target);
        }
        RefreshLiteralPoolsIfChanged(engine);
        return addr;
    }

    /// <summary><see cref="TryMaterializeAssertHelper"/> for a call that found
    /// no address. No mutation follows it to tell the host how long its buffer
    /// is now, and the next query's code would go over the copy.</summary>
    private int LinkLateHelper(Activation engine, int fid)
    {
        bool owned = EngineOwnsHostBuffer(engine);
        int length = engine.ProgramLength;
        int address = TryMaterializeAssertHelper(engine, fid);
        if (owned && engine.ProgramLength != length) SyncPersistentFromEngine(engine);
        return address;
    }

    /// <summary>Records that <paramref name="engine"/>'s buffer holds a copy of
    /// the helper <paramref name="fid"/> at <paramref name="addr"/>, linked from
    /// <paramref name="pred"/>: a later query on the buffer whose setup linked
    /// the helper into its own code calls this copy from what it asserts,
    /// instead of linking one more (<see cref="TryMaterializeAssertHelper"/>).</summary>
    private void NoteHelperCopy(Activation engine, int fid,
        Shumway.Compiler.Wam.CompiledPredicate pred, int addr)
        => (GetOrCreateChainTable(engine).HelperCopies ??= new())[fid] = (pred, addr);

    /// <summary>Refreshes the activation's copies of the literal pools when
    /// a pool's version moved since they were taken (query setup or the last
    /// refresh): a new or reused id, a sweep. Unchanged versions skip the
    /// three <c>Snapshot()</c> copies, the common case: an asserted fact like
    /// <c>next_char_i(42)</c> interns nothing. The image pool is read live
    /// (ADR-063): a fact asserted at run time interns one per compound head.</summary>
    internal void RefreshLiteralPoolsIfChanged(Activation engine)
    {
        // Per engine (one with no record refreshes unconditionally; a
        // refresh is idempotent).
        var versions = engine.LiteralPoolVersions ??= new int[3] { -1, -1, -1 };
        if (_literalPools.Strings.Version == versions[0]
            && _literalPools.Floats.Version == versions[1]
            && _literalPools.BigInts.Version == versions[2])
            return;
        engine.RefreshLiteralPoolsCallback?.Invoke(
            _literalPools.Strings.Snapshot(),
            _literalPools.Floats.Snapshot(),
            _literalPools.BigInts.Snapshot());
        RecordPoolVersions(versions);
    }

    private void RecordPoolVersions(int[] versions)
    {
        versions[0] = _literalPools.Strings.Version;
        versions[1] = _literalPools.Floats.Version;
        versions[2] = _literalPools.BigInts.Version;
    }

    /// <summary>ADR-015 chunk C step 4: incrementally compile and append a
    /// newly asserted clause's bytecode, then patch the chain's tail
    /// <c>&lt;next&gt;</c> operand to link it in. Avoids a full predicate
    /// recompile — the per-assertz cost stays O(clause size) rather than
    /// O(predicate size). Falls back silently (no-op) when the predicate's
    /// chain isn't in the new structure (paso-3 trust_me tail or indexed
    /// dispatch); in those cases the chunk-C redirect handles the update.
    ///
    /// <para>Broadcast entry point: applies the extension to the
    /// mutating engine and to every other live engine's buffer (each via
    /// its own chain table), so suspended outer/nested queries observe the
    /// assert when they resume — the single-code-space semantics SWI /
    /// GProlog give natively. Single-engine callers pay nothing (the
    /// other-engines list is null).</para></summary>
    internal void AppendDynamicClauseIncremental(
        Activation engine, int functorId, Clause newClause)
    {
        StackDiag("append", engine, functorId);
        AppendDynamicClauseIncrementalCore(engine, functorId, newClause);
        if (OtherLiveEnginesByTable(engine) is { } others)
            foreach (var other in others)
            {
                StackDiag("append-bcast", other, functorId);
                AppendDynamicClauseIncrementalCore(other, functorId, newClause);
            }
    }

    /// <summary>reconciles <paramref name="engine"/>'s dynamic
    /// dispatch view with the authoritative store at a resume boundary
    /// (a mid-query consult returning to its suspended caller). The
    /// mutation broadcast keeps live views coherent when every in-place
    /// patch lands, but a single silently-skipped patch (a guard bail, a
    /// buffer realloc racing a suspended view) leaves a permanent ghost —
    /// a clause visible in one engine's dispatch that the store no longer
    /// holds (Logtalk's loading-stack "file is already loading" error) or
    /// vice versa. Instead of trusting N incremental patches, diff each
    /// chain against the store by clause identity: dead entries get their
    /// died slot patched in this engine's buffer; store clauses missing
    /// from the chain are appended through the normal incremental path.
    /// (Appended late-arrivals land at the chain tail regardless of their
    /// store position — set-visibility is exact, relative order of
    /// clauses this engine never saw may differ from the store.)</summary>
    internal void ReconcileEngineDynamicView(Activation engine)
    {
        if (GetChainTable(engine) is not { } tbl) return;
        if (engine.CurrentProgram is null) return;
        // Snapshot fids: the rebuild path can materialize new trampolines,
        // mutating the dictionary while we walk.
        var fids = new List<int>(tbl.Chains.Keys);
        foreach (int fid in fids)
        {
            if (!tbl.Chains.TryGetValue(fid, out var chain)) continue;
            // Neither side changed since they were found the same. Not
            // compared again: that is the store's size per load.
            long stamp = _dynStore.ChangeStamp(fid);
            if (chain.KnownSameAsStore(stamp)) continue;
            ViewsCompared++;
            var store = _dynStore.TryGetClauses(fid, out var cs)
                ? cs : (IReadOnlyList<Clause>)Array.Empty<Clause>();
            // Set-compare by clause identity: equal → the view is exact.
            // Retired entries are not part of the view: they are the chain's
            // deferred bookkeeping, not clauses.
            bool diverged = store.Count != chain.LiveCount;
            if (!diverged && !EachHasItsOwnLiveEntry(chain, store))
            {
                // Not ReferenceEqualityComparer: a Clause is equal only to
                // itself, and its own hash is cheap where the runtime's
                // identity hash is slow the first time an object is hashed.
                var storeSet = new HashSet<Clause>(store);
                foreach (var e in chain.Entries)
                    if (!e.Retired && !storeSet.Contains(e.Clause)) { diverged = true; break; }
            }
            if (!diverged)
            {
                chain.NoteSameAsStore(stamp);
                continue;
            }
            // Any divergence → rebuild wholesale. A fine-grained diff-append
            // is unsound for a view whose real layout the chain table
            // doesn't describe (indexed buckets — the appends would land in
            // the buckets a second time), and the rebuild is O(store)
            // anyway. It also realigns the table so the next reconcile
            // compares equal.
            RebuildEngineFidChainView(engine, fid);
        }
    }

    // As many stored clauses as live entries, each with a live entry of its
    // own: the same clauses, with no set to build. False when a clause has no
    // sole entry (none, or more than one), which the set compare settles.
    private static bool EachHasItsOwnLiveEntry(DynChainState chain, IReadOnlyList<Clause> store)
    {
        for (int i = 0; i < store.Count; i++)
            if (!chain.TryGetSoleEntry(store[i], out _)) return false;
        return true;
    }

    /// <summary>rebuilds one functor's dynamic-dispatch view in
    /// <paramref name="target"/>'s buffer from the authoritative store.
    /// Needed when the in-place mutation paths can't keep that view
    /// coherent: a chain record the retract broadcast cannot patch would
    /// leave retracted clauses visible forever in that engine. Strategy:
    /// materialize a fresh
    /// chain-layout trampoline, re-link every store clause behind it, and
    /// overwrite the old entry point's first bytes with
    /// <c>execute &lt;new&gt;</c> so already-baked call sites reach the
    /// rebuilt view. The old layout's interior is left intact — a
    /// suspended choice point resuming into it still finds its code
    /// (its clauses now carry dead/stale visibility, which only narrows
    /// what an old goal sees — the safe direction for bookkeeping
    /// predicates).</summary>
    /// <summary>Re-entrancy guard for <see cref="RebuildEngineFidChainView"/>:
    /// the rebuild re-links the store through
    /// <see cref="AppendDynamicClauseIncrementalCore"/>, whose repair paths
    /// call the rebuild — a fresh trampoline always accepts in-place
    /// appends so recursion shouldn't arise, but a guard keeps a
    /// pathological shape from looping. Single-threaded per host.</summary>
    internal bool _inFidViewRebuild;

    internal void RebuildEngineFidChainView(Activation target, int functorId)
    {
        if (_inFidViewRebuild) return;
        ChainViewRebuilds++;
        if (target.CurrentProgram is null
            || target.DynamicFailStubAddr <= 0
            || target.CurrentFunctorAddresses is not Shumway.Core.LayeredIntMap<int> addrMap
            || !addrMap.TryGetValue(functorId, out int oldAddr)
            || Shumway.Core.CallTarget.IsUnresolved(oldAddr)
            || Activation.IsResumeMarker(oldAddr)
            || oldAddr < 0
            || oldAddr + 5 > target.CurrentProgram.Length)
            return;
        _inFidViewRebuild = true;
        try
        {
            // Drop the stale chain record so MaterializeDynamicTrampoline
            // builds fresh state, then re-link the current store.
            var table = GetOrCreateChainTable(target);
            // The entry of the chain it drops. Another than oldAddr when a query
            // on this buffer repaired the chain after target was set up: it has
            // to lead to the new chain too, no mutation reaches the old one.
            int droppedAddr = table.Chains.TryGetValue(functorId, out var dropped)
                ? dropped.TrampolineExecuteOperandAddr - 2 : -1;
            table.Drop(functorId);
            MaterializeDynamicTrampoline(target, functorId);
            if (_dynStore.TryGetClauses(functorId, out var cs))
                foreach (var c in cs)
                    AppendDynamicClauseIncrementalCore(target, functorId, c);
            if (!addrMap.TryGetValue(functorId, out int newAddr) || newAddr == oldAddr)
                return;
            // Redirect the old entry point. Any dynamic layout starts with
            // enter_dynamic (1 byte) + a dispatch opcode of ≥5 bytes, so a
            // 5-byte execute always fits without clobbering a chain
            // instruction a suspended CP could resume at.
            var program = target.CurrentProgram!;
            program[oldAddr] = (byte)Shumway.Core.Opcode.Execute;
            Shumway.Core.BytecodeIO.WriteInt32(program, oldAddr + 1, newAddr);
            if (droppedAddr >= 0 && droppedAddr != oldAddr && droppedAddr != newAddr
                && droppedAddr + 5 <= target.ProgramLength
                && (Opcode)program[droppedAddr] == Opcode.EnterDynamic)
            {
                program[droppedAddr] = (byte)Opcode.Execute;
                Shumway.Core.BytecodeIO.WriteInt32(program, droppedAddr + 1, newAddr);
            }
        }
        finally { _inFidViewRebuild = false; }
    }

    /// <summary>Diag (SHUMWAY_STACK_DIAG, read once) — traces the dynamic
    /// mutation fan-out for one predicate: "1" traces Logtalk's
    /// '$lgt_file_loading_stack_'/2 (the original target); any other
    /// value names the functor to trace. The diagnostic that pinned both
    /// the misaligned index-based retract patch and the indexed-layout
    /// ghost views.</summary>
    private static readonly string? StackDiagTarget =
        Environment.GetEnvironmentVariable("SHUMWAY_STACK_DIAG") switch
        {
            null or "" or "0" => null,
            "1" => "$lgt_file_loading_stack_",
            var v => v,
        };
    private static readonly bool StackDiagEnabled = StackDiagTarget is not null;

    private void StackDiag(string op, Activation engine, int functorId)
    {
        if (!StackDiagEnabled) return;
        var (aid, ar) = FunctorTable.Lookup(functorId);
        string name = AtomTable.GetById(aid)?.Name ?? "?";
        if (name != StackDiagTarget) return;
        var tbl = GetChainTable(engine);
        int entries = tbl is not null && tbl.Chains.TryGetValue(functorId, out var ch)
            ? ch.Entries.Count : -1;
        Console.Error.WriteLine(
            $"[STK-{op}] eng={System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(engine):X8}"
            + $" buf={(engine.CurrentProgram is { } p ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(p).ToString("X8") : "null")}"
            + $" tbl={(tbl is not null ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(tbl).ToString("X8") : "null")}"
            + $" owns={EngineOwnsHostBuffer(engine)} entries={entries}");
    }

    private void AppendDynamicClauseIncrementalCore(
        Activation engine, int functorId, Clause newClause)
    {
        // Chain extension applies only when
        // chain state is populated (i.e. the predicate was compiled
        // as a try_me_else chain). Otherwise the layout is some
        // form of indexed dispatch that didn't handle
        // — for a hot predicate, request a persistent rebuild so the
        // next query sees the new clause through a fresh compile.
        // resolve chain state through this engine's table (the
        // one describing its buffer; see DynChainTable) and capture buffer
        // ownership before any AppendCode.
        bool ownsHost = EngineOwnsHostBuffer(engine);
        var chainTable = GetChainTable(engine);
        // mid-query trampoline materialisation. If the
        // predicate was auto-promoted mid-query via EnsureDynamic
        // (implicit_dynamic=true with a runtime-bound assertz head),
        // _dynStore.Functors holds it but no chain state was ever
        // built — the trampoline lives in bytecode emitted by
        // SetupQueryFromTerm, and that ran before the auto-promote.
        // Build a fresh trampoline now so the extension
        // below has something to extend.
        if ((chainTable is null || !chainTable.Chains.ContainsKey(functorId))
            && _dynStore.IsDynamic(functorId)
            && engine.CurrentProgram is not null
            && engine.DynamicFailStubAddr > 0)
        {
            MaterializeDynamicTrampoline(engine, functorId);
            chainTable ??= GetChainTable(engine);
        }

        if (chainTable is null
            || !chainTable.Chains.TryGetValue(functorId, out var chain)
            || chain.TailNextAddr < 0
            || engine.CurrentProgram is null
            || engine.DynamicFailStubAddr <= 0)
        {
            // an unextendable chain record (a trust_me tail) means this engine's
            // live view can't take the clause in place — without repair its
            // dispatch silently diverges from the store forever (the
            // '$lgt_current_object_' stuck-entries signature). Rebuild the
            // fid's view wholesale; the rebuilt chain absorbs the whole
            // store, new clause included.
            RebuildEngineFidChainView(engine, functorId);
            return;
        }

        // last-line safety: skip the in-place extend when the
        // chain is stale relative to the live buffer (the tail-next patch
        // below would splice into instruction interior → "reserved_invalid
        // / 0xCF" corruption). With per-engine chain tables this should
        // never fire — a table only ever describes its own engine's
        // buffer — but if it does, fall back to the store (authoritative),
        // force a host rebuild, and repair this engine's live view.
        // NB: checked against ProgramLength (content), not CurrentProgram
        // .Length (capacity) — a chain reaching past this activation's
        // believed content end means its append position is stale and an
        // in-place extend would overwrite live entries.
        // Incremental, not the full walk: validating every entry here made
        // each assertz O(chain), so growing a predicate was quadratic in its
        // own size. Entries already validated against this buffer stay valid
        // -- content never shrinks on the same array -- and only the ones
        // added since need looking at.
        if (DynChainStaleIncremental(engine.CurrentProgram!, engine.ProgramLength,
                chain, engine.DynamicFailStubAddr)
            || !IsChainInstructionAt(engine.CurrentProgram, chain.TailNextAddr - 1))
        {
            InvalidatePersistent();
            RebuildEngineFidChainView(engine, functorId);
            return;
        }

        // Apply the same transforms the setup path runs — dynamic clauses
        // share a flat module rewrite context (shared helper
        // with a fact fast path).
        var compiledClause = CompileRuntimeAssertClause(engine, functorId, newClause);
        if (compiledClause is null) return;

        // Build the chunk:
        //   retry_me_else <fail-stub>   (5 bytes — chain op, <next>=fail-stub)
        //   check_visible <born> <died> (17 bytes)
        //   <body bytes>
        var emitter = _chunkEmitter ??= new BytecodeEmitter();
        emitter.Reset();
        emitter.EmitRetryMeElse(engine.DynamicFailStubAddr);
        const int NextOperandLocal = 1;        // position of <next> operand
        emitter.EmitCheckVisible(born: _dbGeneration.Value, died: long.MaxValue);
        const int DiedOperandLocal = 5 + 9;    // retry_me_else (5) + opcode (1) + born (8)
        int bodyStartLocal = emitter.Position;
        emitter.AppendBytes(compiledClause.Bytecode);
        // The chunk stays in the emitter's array until it is copied where
        // it goes: an array of its own was one more copy of the clause's
        // code at every assert.
        int chunkLength = emitter.Position;

        // try the free-list (chunks reclaimed by a prior
        // GC) before extending the program buffer. Tripwire: a reused
        // chunk must not contain the tail slot we're about to patch —
        // copying into it would destroy the live tail and the patch below
        // would write the chunk's own address into its own <next> operand
        // (a self-referential chain = an unbreakable dispatch cycle).
        int chunkAddr = TryReuseFreeChunk(chainTable.FreeChunks, chunkLength);
        if (chunkAddr >= 0
            && chain.TailNextAddr >= chunkAddr
            && chain.TailNextAddr < chunkAddr + chunkLength)
        {
            ChainCorruptionRecover(
                "assertz-chain-reuse", engine, functorId,
                $"reused chunk [{chunkAddr}..{chunkAddr + chunkLength}) contains tail slot {chain.TailNextAddr}");
            return;
        }
        if (chunkAddr >= 0)
            Array.Copy(emitter.Buffered, 0, engine.CurrentProgram!, chunkAddr, chunkLength);
        else
            chunkAddr = engine.AppendCode(emitter.Buffered, chunkLength);
        var program = engine.CurrentProgram!;

        // Patch call sites inside the body to absolute targets.
        foreach (var site in compiledClause.CallSites)
        {
            int operandPos = chunkAddr + bodyStartLocal + site.OpcodeOffset + 1;
            int target = OutlivingCallTarget(engine, site.CalleeFunctorId);
            Shumway.Core.BytecodeIO.WriteInt32(engine.CurrentProgram!, operandPos, target);
        }
        program = engine.CurrentProgram!;   // a copy of a helper may have grown it
        DynamicCodePatcher.RelocateDispatchSites(program, compiledClause, chunkAddr + bodyStartLocal);

        // Link the new clause into the chain: previous tail's <next> now
        // points at our chunk's chain instruction. Tripwire: writing the
        // chunk's own address into a slot inside the chunk itself is the
        // self-cycle — unreachable given the staleness check above, kept
        // as the last line of defense before the corrupting write.
        if (chain.TailNextAddr >= chunkAddr
            && chain.TailNextAddr < chunkAddr + chunkLength)
        {
            ChainCorruptionRecover(
                "assertz-chain-patch", engine, functorId,
                $"chunk {chunkAddr} would self-splice at tail slot {chain.TailNextAddr}");
            return;
        }
        Shumway.Core.BytecodeIO.WriteInt32(program, chain.TailNextAddr, chunkAddr);

        // Update chain state.
        chain.AppendEntry(new DynChainEntry(
            newClause,
            died: chunkAddr + DiedOperandLocal,
            next: chunkAddr + NextOperandLocal,
            chunkAddr: chunkAddr,
            chunkLength: chunkLength));
        chain.FollowStore(_dynStore.LastChange(functorId), newClause, added: true);
        chain.TailNextAddr = chunkAddr + NextOperandLocal;
        ChainPatcher.NoteClauseChunk(chainTable, chunkAddr, chunkLength, compiledClause.Bytecode,
            Shumway.Compiler.Wam.CodeAtoms.Of(compiledClause).Ids);

        // AppendCode may have reallocated the buffer;
        // refresh PrologEngine's reference so the next query sees the
        // live buffer (owner engine) — or, when this engine's buffer is
        // no longer the host's (a nested query rebuilt it), mark the
        // host buffer for rebuild: the newer buffer did not get this
        // in-place extension and would otherwise miss the clause on
        // cross-query reuse.
        SyncOrInvalidateAfterMutation(engine, ownsHost);

        // The clause may have interned new literals — refresh the
        // interpreter so check_visible isn't running against a stale
        // pool snapshot for any subsequent call (skipped
        // when the pools didn't grow).
        RefreshLiteralPoolsIfChanged(engine);
    }

    /// <summary>Test hook: returns the chain's current tail-next address
    /// (where the next assertz would patch), or <c>null</c> when no chain
    /// state exists.</summary>
    internal int? PeekTailNextAddr(int functorId)
    {
        if (!DynChains.Chains.TryGetValue(functorId, out var chain)) return null;
        return chain.TailNextAddr;
    }

    /// <summary>Test hook: returns the chain's current head-clause
    /// address — what asserta will demote to retry_me_else + nops on the
    /// next call.</summary>
    internal int? PeekHeadClauseAddr(int functorId)
    {
        if (!DynChains.Chains.TryGetValue(functorId, out var chain)) return null;
        return chain.HeadClauseAddr;
    }

    /// <summary>ADR-015 chunk C step 4 — asserta path. Compiles the new
    /// clause as a chunk headed by <c>try_me_else &lt;old-head&gt;</c>,
    /// appends it, demotes the previous head's <c>try_me_else</c> in
    /// place to <c>retry_me_else &lt;same-next&gt;</c> + 4 nops (same
    /// 9-byte footprint), and patches the trampoline's
    /// <c>execute &lt;chain-head&gt;</c> to the new chunk. Falls back
    /// silently when the chain doesn't have a trampoline (paso-3
    /// emission or indexed dispatch).
    ///
    /// <para>Broadcast entry point (see
    /// <see cref="AppendDynamicClauseIncremental"/>).</para></summary>
    internal void PrependDynamicClauseIncremental(
        Activation engine, int functorId, Clause newClause)
    {
        StackDiag("prepend", engine, functorId);
        PrependDynamicClauseIncrementalCore(engine, functorId, newClause);
        if (OtherLiveEnginesByTable(engine) is { } others)
            foreach (var other in others)
            {
                StackDiag("prepend-bcast", other, functorId);
                PrependDynamicClauseIncrementalCore(other, functorId, newClause);
            }
    }

    private void PrependDynamicClauseIncrementalCore(
        Activation engine, int functorId, Clause newClause)
    {
        // mirror the assertz path: when the predicate was
        // auto-promoted mid-query (no trampoline ever built), build
        // one now so the chain prepend below has a chain to prepend
        // to.
        // resolve chain state through this engine's table and
        // capture buffer ownership before any AppendCode.
        bool ownsHost = EngineOwnsHostBuffer(engine);
        var chainTable = GetChainTable(engine);
        if ((chainTable is null || !chainTable.Chains.ContainsKey(functorId))
            && _dynStore.IsDynamic(functorId)
            && engine.CurrentProgram is not null
            && engine.DynamicFailStubAddr > 0)
        {
            MaterializeDynamicTrampoline(engine, functorId);
            chainTable ??= GetChainTable(engine);
        }
        if (chainTable is null
            || !chainTable.Chains.TryGetValue(functorId, out var chain)
            || chain.TrampolineExecuteOperandAddr < 0
            || engine.CurrentProgram is null)
        {
            // repair this engine's live view (see the assertz
            // counterpart). The rebuild re-links the store in order, so
            // the asserta'd clause (already prepended there) lands at the
            // rebuilt chain's head.
            RebuildEngineFidChainView(engine, functorId);
            return;
        }
        if (engine.DynamicFailStubAddr <= 0) return;

        // last-line safety: skip the in-place prepend when the
        // chain is stale (the head-demotion / trampoline patch would write
        // past the live buffer or into an unrelated instruction). With
        // per-engine chain tables this should never fire; if it does, fall
        // back to the store, force a host rebuild, and repair the view.
        // NB: checked against ProgramLength (content), not capacity —
        // see the assertz path for the stale-append-position rationale.
        if (chain.TrampolineExecuteOperandAddr + sizeof(long) > engine.ProgramLength
            || DynChainStaleIncremental(engine.CurrentProgram!, engine.ProgramLength,
                   chain, engine.DynamicFailStubAddr)
            || (chain.HeadClauseAddr >= 0
                && !IsChainInstructionAt(engine.CurrentProgram, chain.HeadClauseAddr)))
        {
            InvalidatePersistent();
            RebuildEngineFidChainView(engine, functorId);
            return;
        }

        var (_, arity) = FunctorTable.Lookup(functorId);

        // Same transform pipeline as the setup path (shared
        // helper with a fact fast path).
        var compiledClause = CompileRuntimeAssertClause(engine, functorId, newClause);
        if (compiledClause is null) return;

        // Chunk layout:
        //   try_me_else <chain-head-target>, <arity>   (9 bytes)
        //   check_visible <born> <died>                (17 bytes)
        //   <body>
        int oldHead = chain.HeadClauseAddr;
        int chainHeadTarget = oldHead >= 0 ? oldHead : engine.DynamicFailStubAddr;

        var emitter = _chunkEmitter ??= new BytecodeEmitter();
        emitter.Reset();
        emitter.EmitTryMeElse(chainHeadTarget, arity);
        const int NextOperandLocal = 1;
        emitter.EmitCheckVisible(born: _dbGeneration.Value, died: long.MaxValue);
        const int DiedOperandLocal = 9 + 9;            // try_me_else (9) + opcode (1) + born (8)
        int bodyStartLocal = emitter.Position;
        emitter.AppendBytes(compiledClause.Bytecode);
        // The chunk stays in the emitter's array until it is copied where
        // it goes: an array of its own was one more copy of the clause's
        // code at every assert.
        int chunkLength = emitter.Position;

        // try the free-list before extending the program.
        // Tripwire (mirrors the assertz path): a reused chunk must not
        // contain the trampoline operand or the old head we patch below.
        int chunkAddr = TryReuseFreeChunk(chainTable.FreeChunks, chunkLength);
        if (chunkAddr >= 0
            && ((chain.TrampolineExecuteOperandAddr >= chunkAddr
                 && chain.TrampolineExecuteOperandAddr < chunkAddr + chunkLength)
                || (oldHead >= chunkAddr && oldHead < chunkAddr + chunkLength)))
        {
            ChainCorruptionRecover(
                "asserta-chain-reuse", engine, functorId,
                $"reused chunk [{chunkAddr}..{chunkAddr + chunkLength}) overlaps live patch slots");
            return;
        }
        if (chunkAddr >= 0)
            Array.Copy(emitter.Buffered, 0, engine.CurrentProgram!, chunkAddr, chunkLength);
        else
            chunkAddr = engine.AppendCode(emitter.Buffered, chunkLength);
        var program = engine.CurrentProgram!;

        // Patch the body's call sites.
        foreach (var site in compiledClause.CallSites)
        {
            int operandPos = chunkAddr + bodyStartLocal + site.OpcodeOffset + 1;
            int target = OutlivingCallTarget(engine, site.CalleeFunctorId);
            Shumway.Core.BytecodeIO.WriteInt32(engine.CurrentProgram!, operandPos, target);
        }
        program = engine.CurrentProgram!;   // a copy of a helper may have grown it
        DynamicCodePatcher.RelocateDispatchSites(program, compiledClause, chunkAddr + bodyStartLocal);

        // Demote the previous head's try_me_else (9 bytes) to
        // retry_me_else <same-next> (5 bytes) + 4 nops. The address
        // operand at +1..+4 stays — retry_me_else uses it as its <next>.
        if (oldHead >= 0)
        {
            program[oldHead] = (byte)Shumway.Core.Opcode.RetryMeElse;
            program[oldHead + 5] = (byte)Shumway.Core.Opcode.Nop;
            program[oldHead + 6] = (byte)Shumway.Core.Opcode.Nop;
            program[oldHead + 7] = (byte)Shumway.Core.Opcode.Nop;
            program[oldHead + 8] = (byte)Shumway.Core.Opcode.Nop;
        }

        // Patch the trampoline's execute operand to the new head.
        Shumway.Core.BytecodeIO.WriteInt32(
            program, chain.TrampolineExecuteOperandAddr, chunkAddr);

        // Update chain state. The new clause is now the head; existing
        // entries shift one to the right, matching _dynamicClauses where
        // asserta prepended.
        chain.HeadClauseAddr = chunkAddr;
        chain.PrependEntry(new DynChainEntry(
            newClause,
            died: chunkAddr + DiedOperandLocal,
            next: chunkAddr + NextOperandLocal,
            chunkAddr: chunkAddr,
            chunkLength: chunkLength), oldHead);
        chain.FollowStore(_dynStore.LastChange(functorId), newClause, added: true);
        ChainPatcher.NoteClauseChunk(chainTable, chunkAddr, chunkLength, compiledClause.Bytecode,
            Shumway.Compiler.Wam.CodeAtoms.Of(compiledClause).Ids);
        // If this was the first ever clause, the new chunk is also the tail.
        if (chain.TailNextAddr < 0 && chain.Entries.Count == 1)
            chain.TailNextAddr = chunkAddr + NextOperandLocal;

        // keep the persistent-buffer reference in sync
        // (owner engine) — or mark the host buffer for rebuild when this
        // engine's buffer is no longer the host's.
        SyncOrInvalidateAfterMutation(engine, ownsHost);

        // Refresh interpreter pools — same reasoning as the assertz path
        // (skipped when the pools didn't grow).
        RefreshLiteralPoolsIfChanged(engine);
    }

    /// <summary>ADR-015 chunk C: recompiles a dynamic predicate from its
    /// current clauses and appends the bytecode to the running program,
    /// returning the new entry address. Invoked lazily — on the first call
    /// to the predicate after an <c>assertz</c> / <c>retract</c> /
    /// <c>abolish</c> marked it stale. The clauses run through the same
    /// transform pipeline as query setup; the predicate is compiled
    /// unindexed (so there are no switch tables to merge into the running
    /// interpreter) and linked against the query's existing symbol map, so
    /// its body's calls into static — or other dynamic — predicates
    /// resolve. Old compiled bodies are left in place, so a call already
    /// backtracking through one keeps its clause set (the logical update
    /// view).</summary>
    /// <summary>ADR-015 chunk C step 4: patch the bytecode <c>died</c>
    /// slot of the clause at index <paramref name="clauseIndex"/> in
    /// <paramref name="functorId"/>'s chain. The next call's
    /// <c>check_visible</c> reads it and filters the clause out. Sets
    /// <c>died</c> to the current <see cref="DbGeneration"/> — the
    /// generation already bumped by the surrounding modification, so a
    /// query whose captured view-gen is below it still sees the clause.
    /// After patching the slot, also drops the chain entry — the chain
    /// stays aligned with <see cref="_dynamicClauses"/>.</summary>
    /// <summary>true if any of a dynamic chain's cached byte
    /// offsets fall outside the writable range of the live program buffer.
    /// A stale chain entry (its <see cref="_dynChains"/> record indexing a
    /// buffer since rebuilt smaller) would make an in-place died / next
    /// patch write past the array; the callers skip that in-place patch and
    /// fall back to the store (which is already authoritative) rather than
    /// crash. An 8-byte tail margin covers both the int32 <c>next</c> and
    /// int64 <c>died</c> operands with one check.</summary>
    /// <summary>The two staleness checks above, but only over the entries not
    /// already validated against this program buffer. An entry's offsets
    /// cannot move while the buffer is the same array object, so a previous
    /// sweep's verdict on it still holds; head, tail and the fail stub are
    /// re-checked every time because those do move. A failure re-arms the full
    /// check for next time rather than leaving a half-verified chain.</summary>
    private static bool DynChainStaleIncremental(
        byte[] program, int length, DynChainState chain, int failStub)
    {
        static bool Bad(int addr, int len) => addr > 0 && addr + sizeof(long) > len;
        if (Bad(chain.HeadClauseAddr, length)
            || Bad(chain.TailNextAddr, length)
            || Bad(failStub, length)
            || (chain.HeadClauseAddr >= 0
                && !IsChainInstructionAt(program, chain.HeadClauseAddr)))
        {
            chain.ResetVerification();
            return true;
        }
        // The entries from `from` up to `to` were validated against this
        // buffer: the ones before and after them are looked at.
        bool same = ReferenceEquals(program, chain.VerifiedProgram);
        int from = same ? chain.VerifiedFrom : 0, to = same ? chain.VerifiedCount : 0;
        int count = chain.Entries.Count;
        if (to > count || from > to) { from = 0; to = 0; }
        int looked = 0;
        for (int i = 0; i < count; i++)
        {
            if (i == from && to > from) { i = to - 1; continue; }
            looked++;
            var e = chain.Entries[i];
            if (Bad(e.NextOperandAddr, length)
                || Bad(e.DiedOperandAddr, length)
                || !IsChainInstructionAt(program, e.NextOperandAddr - 1))
            {
                chain.ResetVerification();
                return true;
            }
        }
        ChainEntriesVerified += looked;
        chain.VerifiedProgram = program;
        chain.VerifiedFrom = 0;
        chain.VerifiedCount = count;
        return false;
    }

    /// <summary>Chain entries actually re-validated by reclamation. The full
    /// check looked at every live clause on every sweep.</summary>
    internal static long ChainEntriesVerified;

    /// <summary>O(1) structural staleness check: the byte at
    /// <paramref name="opcodeAddr"/> must be a chain instruction
    /// (<c>try_me_else</c> / <c>retry_me_else</c>). A dynamic chain's
    /// <c>TailNextAddr</c> is the <c>&lt;next&gt;</c> operand at offset +1 of
    /// such an instruction; if the opcode byte before it isn't one, the cached
    /// chain no longer maps to the live bytecode (stale-but-in-range) and an
    /// in-place patch there would corrupt an unrelated instruction. Cheaper
    /// than re-walking every entry, so safe on the hot assertz path.</summary>
    private static bool IsChainInstructionAt(byte[]? program, int opcodeAddr)
    {
        if (program is null || opcodeAddr < 0 || opcodeAddr >= program.Length)
            return false;
        byte op = program[opcodeAddr];
        return op == (byte)Shumway.Core.Opcode.TryMeElse
            || op == (byte)Shumway.Core.Opcode.RetryMeElse;
    }

    /// <summary>broadcast counterpart of the per-clause died patch: finds
    /// the target engine's chain
    /// entries whose <see cref="DynChainEntry.Clause"/> is the retracted
    /// clause (reference identity — the store and every chain share the
    /// same Clause objects) and patches each one's died slot in that
    /// engine's buffer. By-reference matching (not by index) because a
    /// suspended engine's chain may be missing entries the mutating
    /// engine's has (an append it never received pre-registration), so
    /// positions need not line up.</summary>
    /// <returns>Number of chain entries matched (and retired). 0 means
    /// this engine's chain has no record of the clause — either it never
    /// received it (fine: not visible either) or its view uses a layout
    /// the chain table doesn't describe (indexed) — the caller decides
    /// whether to rebuild.</returns>
    /// <param name="hintIndex">Where the clause sat in the STORE's list. The
    /// chain usually mirrors it, so this is usually the entry — but the chain
    /// can lag the store, which is why this is a hint and not an index. It is
    /// trusted only when the chain holds exactly one entry for the clause,
    /// since then there is provably nothing else the walk could find; anything
    /// else falls back to the walk, which is what this always did.</param>
    /// <summary>Died-slot patches that took the hint instead of walking the
    /// chain — the walk was O(clauses) on every retract.</summary>
    internal long ChainPatchHints;

    /// <summary>Chain links actually re-threaded by reclamation. The full pass
    /// rewrote one per live clause on every sweep.</summary>
    internal long ChainRethreadLinks;

    /// <summary>Chain entries for <paramref name="fid"/> whose chunk came from
    /// a source block, as the chain has been counting them, and the same
    /// number counted the slow way. Equal unless the bookkeeping has drifted.</summary>
    internal (int Counted, int Actual) SourceBlockEntryCheck(Activation engine, int fid)
    {
        if (GetChainTable(engine) is not { } tbl
            || !tbl.Chains.TryGetValue(fid, out var chain)) return (0, 0);
        int actual = 0;
        foreach (var e in chain.Entries)
            if (!e.Retired && e.ChunkAddr < 0) actual++;
        return (chain.SourceBlockEntries, actual);
    }

    private int PatchDiedFromChainByClause(Activation engine, int functorId,
        Clause clause)
    {
        bool diag = StackDiagEnabled;
        if (GetChainTable(engine) is not { } tbl
            || !tbl.Chains.TryGetValue(functorId, out var chain))
        {
            if (diag) StackDiag("died-NOCHAIN", engine, functorId);
            return 0;
        }
        var program = engine.CurrentProgram;
        int matched = 0, patched = 0;
        // The chain knows the single live entry holding this clause, so the
        // ordinary retract is a lookup and a retirement, no walk. A clause
        // the map cannot answer for -- several entries once held it, or the
        // chain lags the store -- takes the walk, which retires every match
        // in place.
        if (chain.TryGetSoleEntry(clause, out var sole))
        {
            ChainPatchHints++;
            RetireChainEntry(chain, sole!, program, ref matched, ref patched);
        }
        else
        {
            foreach (var entry in chain.Entries)
            {
                if (entry.Retired || !ReferenceEquals(entry.Clause, clause))
                    continue;
                RetireChainEntry(chain, entry, program, ref matched, ref patched);
            }
        }
        chain.FollowStore(_dynStore.LastChange(functorId), clause, added: false);
        if (diag) StackDiag($"died-m{matched}p{patched}", engine, functorId);
        return matched;
    }

    private void RetireChainEntry(DynChainState chain, DynChainEntry entry,
        byte[]? program, ref int matched, ref int patched)
    {
        matched++;
        if (program is not null && entry.DiedOperandAddr > 0
            && entry.DiedOperandAddr + sizeof(long) <= program.Length
            && IsChainInstructionAt(program, entry.NextOperandAddr - 1))
        {
            BytecodeIO.WriteInt64(program, entry.DiedOperandAddr, _dbGeneration.Value);
            patched++;
        }
        if (entry.ChunkAddr >= 0)
            chain.DeadChunks.Add((entry.ChunkAddr, entry.ChunkLength));
        chain.RetireEntry(entry, _dbGeneration.Value);
    }

    /// <summary>Builds the per-functor chain state by walking the linked
    /// program for each dynamic predicate's compiled bytecode and locating
    /// the trampoline + each clause's <c>check_visible</c>. Called by
    /// <see cref="SetupQueryFromTerm"/> once the linked program is in
    /// place; subsequent mid-query <c>assertz</c> / <c>retract</c> /
    /// <c>abolish</c> mutate chain state and the live program in place,
    /// no rebuild needed.</summary>
    private void PopulateDynChains(
        byte[] program,
        IReadOnlyDictionary<int, int> addressMap,
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> predicatesByAddress)
    {
        DynChains.DropAll();
        var seen = new HashSet<int>();
        foreach (int fid in _dynStore.Functors)
            if (seen.Add(fid))
                PopulateDynChainViaAddressMap(fid, program, addressMap, predicatesByAddress);
        foreach (int fid in _dynStore.ClauseFunctors)
            if (seen.Add(fid))
                PopulateDynChainViaAddressMap(fid, program, addressMap, predicatesByAddress);
    }

    // The atoms of the dynamic region, claimed clause by clause where a chain
    // knows the clause's chunk, so a chunk the chain gives up gives its atoms up;
    // what a predicate's code names outside its chunks claims for the buffer's
    // life. A key of a switch table is not claimed: its clause's chunk names it,
    // and a key that outlives its clauses keeps a bucket of dead clauses and of
    // those for any key, which is what any other key reaches too.
    private void NoteDynamicRegionAtoms(byte[] program, Shumway.Compiler.Wam.Linker.LinkResult link)
    {
        foreach (var pred in link.PredicatesByAddress.Values)
            NoteDynamicPredicateAtoms(program, pred);
    }

    // One predicate's, once its chain state knows its chunks.
    private void NoteDynamicPredicateAtoms(byte[] program, Shumway.Compiler.Wam.CompiledPredicate pred)
    {
        if (!DynChains.Chains.TryGetValue(pred.FunctorId, out var chain) || chain.Entries.Count == 0)
        {
            ChainPatcher.NoteAtomUnit(DynChains, Shumway.Compiler.Wam.CodeAtoms.Of(pred).Ids);
            return;
        }
        var inChunks = new HashSet<int>();
        foreach (var entry in chain.Entries)
        {
            if (entry.ChunkAddr < 0 || entry.ChunkLength <= 0) continue;
            int[] atoms = Shumway.Compiler.Wam.CodeAtoms.OfRange(program, entry.ChunkAddr, entry.ChunkLength);
            ChainPatcher.NoteChunkAtoms(DynChains, entry.ChunkAddr, entry.ChunkAddr + entry.ChunkLength, atoms);
            inChunks.UnionWith(atoms);
        }
        // The code's operands outside the chunks; the switch keys are left out.
        var rest = new List<int>();
        foreach (int id in Shumway.Compiler.Wam.CodeAtoms.OfRange(pred.Bytecode, 0, pred.Bytecode.Length))
            if (!inChunks.Contains(id)) rest.Add(id);
        ChainPatcher.NoteAtomUnit(DynChains, rest.ToArray());
    }

    private void PopulateDynChainViaAddressMap(
        int fid, byte[] program,
        IReadOnlyDictionary<int, int> addressMap,
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> predicatesByAddress)
    {
        if (!addressMap.TryGetValue(fid, out int predAddr)) return;
        if (!predicatesByAddress.TryGetValue(predAddr, out var pred)) return;
        PopulateDynChainFor(fid, program, predAddr, pred.Bytecode.Length);
    }

    /// <summary>Walks <paramref name="predByteLength"/> bytes of
    /// <paramref name="program"/> starting at <paramref name="predAddr"/>,
    /// pairing each <c>check_visible</c> opcode it finds with the
    /// corresponding clause from <see cref="_dynamicClauses"/> in order.
    /// Replaces any prior chain state for the functor.</summary>
    private void PopulateDynChainFor(
        int fid, byte[] program, int predAddr, int predByteLength)
    {
        DynChains.Drop(fid);
        // Empty dynamic predicates still need chain state for incremental
        // assertz — the empty-stub clause's try_me_else <fail-stub> is the
        // first patch target. So default to an empty clause list rather
        // than skipping when _dynamicClauses has no entry.
        var clauses = _dynStore.TryGetClauses(fid, out var cs)
            ? cs : (IReadOnlyList<Clause>)Array.Empty<Clause>();

        var chain = new DynChainState();
        int pc = predAddr;
        int end = predAddr + predByteLength;
        int clauseIndex = 0;
        int pendingNextOperand = -1;
        int tailNextOperand = -1;
        // track each chunk's start address as we walk so
        // entries record ChunkAddr / ChunkLength for the free-list
        // reuse on GC. The chunk starts at the chain instruction and
        // ends at the next chain instruction (or the end of the
        // predicate's bytecode). Lengths are filled in retroactively
        // when the next chunk's start is seen.
        int currentChunkStart = -1;
        int inlineAlternatives = 0;

        // Locate the trampoline (enter_dynamic; execute <chain-head>),
        // if any. The trampoline structure was emitted by paso-4's
        // compile path; older paso-3 emission has no Execute after
        // EnterDynamic.
        if (pc < end && program[pc] == (byte)Shumway.Core.Opcode.EnterDynamic
            && pc + 1 < end && program[pc + 1] == (byte)Shumway.Core.Opcode.Execute)
        {
            chain.TrampolineExecuteOperandAddr = pc + 2;
            chain.HeadClauseAddr =
                Shumway.Core.BytecodeIO.ReadInt32(program, pc + 2);
            // ADR-041 — the dispatch-time selector resolves a trampoline pc
            // to its functor through this map. Setup-compiled predicates in a
            // reused persistent buffer are in no later query's
            // PredicatesByAddress snapshot, so without this entry their
            // chains never select CP-free (Logtalk's '$lgt_current_category_'
            // lookup leaked its chain CP into every ^^ cache miss).
            DynChains.TrampolineFids[predAddr] = fid;
            // Advance past the trampoline (EnterDynamic + Execute = 6 bytes).
            pc += 6;
        }
        while (pc < end)
        {
            var info = Shumway.Core.OpcodeTable.Get(program[pc]);
            // A soft cut compiled inline has a try_me_else and a trust_me of
            // its own inside its clause, no link of the chain.
            if (info.Op == Shumway.Core.Opcode.TryMeElse
                && Shumway.Core.BytecodeIO.ReadInt32(program, pc + 5)
                    == Shumway.Core.OpcodeTable.InlineIteCpArity)
                inlineAlternatives++;
            else if (info.Op == Shumway.Core.Opcode.TrustMe && inlineAlternatives > 0)
                inlineAlternatives--;
            else if (info.Op == Shumway.Core.Opcode.TryMeElse
                || info.Op == Shumway.Core.Opcode.RetryMeElse)
            {
                // a new chain instruction marks a chunk
                // boundary. Close out the previous chunk's length on
                // the most-recent entry (if any).
                if (currentChunkStart >= 0 && chain.Entries.Count > 0)
                {
                    var last = chain.Entries[^1];
                    if (last.ChunkAddr == currentChunkStart)
                        last.ChunkLength = pc - currentChunkStart;
                }
                currentChunkStart = pc;
                pendingNextOperand = pc + 1;
                tailNextOperand = pc + 1;
            }
            else if (info.Op == Shumway.Core.Opcode.TrustMe)
            {
                pendingNextOperand = -1;
                tailNextOperand = -1;   // not patchable
            }
            else if (info.Op == Shumway.Core.Opcode.CheckVisible
                     && clauseIndex < clauses.Count)
            {
                chain.AppendEntry(new DynChainEntry(
                    clauses[clauseIndex],
                    died: pc + 9,
                    next: pendingNextOperand,
                    chunkAddr: currentChunkStart,
                    chunkLength: 0));   // patched on next chunk start / end
                pendingNextOperand = -1;
                clauseIndex++;
            }
            pc += info.Size;
        }
        // Close out the final chunk's length.
        if (currentChunkStart >= 0 && chain.Entries.Count > 0)
        {
            var last = chain.Entries[^1];
            if (last.ChunkAddr == currentChunkStart && last.ChunkLength == 0)
                last.ChunkLength = end - currentChunkStart;
        }
        chain.TailNextAddr = tailNextOperand;
        // Always record chain state when a tail-next exists, even when
        // _dynamicClauses is empty (declared-but-never-asserted dynamic
        // predicates have the empty-stub clause as the patch target for
        // the first incremental assertz).
        if (chain.Entries.Count > 0 || tailNextOperand >= 0)
            DynChains.Register(fid, chain);
    }

}
