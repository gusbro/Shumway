using System.Text;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Lexer;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;

namespace Shumway.Embedding;

/// <summary>
/// Writes a <see cref="Bundle"/> to the on-disk Shumway bundle format
/// (see <see cref="BundleFormat"/> for the layout).
///
/// <para>The writer validates the bundle by running every entry through a
/// throwaway <see cref="PrologEngine"/>'s consult / first-query path. Any
/// parse or compile error surfaces here rather than at deployment.</para>
///
/// <para>Set <c>includeCompiledBytecode</c> to embed a compiled-bytecode
/// payload for each entry (produced via <see cref="CompiledModuleCodec"/>).
/// Bundles produced without that flag still round-trip correctly; their
/// entries simply expose <c>CompiledBytecode == null</c>.</para>
/// </summary>
public static class BundleWriter
{
    public static void WriteToFile(Bundle bundle, string path,
        bool includeCompiledBytecode = false,
        bool includeCompiledIl = false,
        bool stripWam = false)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(path);
        File.WriteAllBytes(path,
            ToBytes(bundle, includeCompiledBytecode, includeCompiledIl, stripWam));
    }

    public static byte[] ToBytes(Bundle bundle,
        bool includeCompiledBytecode = false,
        bool includeCompiledIl = false,
        bool stripWam = false,
        IReadOnlyCollection<(string Module, PredicateRef Pred)>? regionPruneSeeds = null)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        using var held = Shumway.Core.AtomTable.HoldCollections();
        ValidateOrThrow(bundle);
        // --strip-wam only makes sense alongside IL: it drops the WAM bodies of
        // IL-promoted predicates, which only exist when IL is built.
        if (stripWam && !includeCompiledIl)
            throw new ArgumentException("stripWam requires includeCompiledIl.", nameof(stripWam));
        if (includeCompiledIl && !Shumway.Core.RuntimeCaps.SupportsRuntimeCodegen)
            throw new NotSupportedException(
                "Compiled IL is built with Reflection.Emit, which this runtime (Native AOT, or a browser) does not have.");

        // If the caller asked for compiled blobs and an entry doesn't already
        // carry one, synthesise it now from the source — keeping the writer
        // ergonomic for hand-built bundles (the typical case in tests / CLI).
        BundleEntry[] effective = bundle.Entries.ToArray();
        if (includeCompiledBytecode || includeCompiledIl)
        {
            // One warm engine over the whole
            // bundle, shared by every entry's IL compile. Loading all entries
            // (exactly what the runtime LoadBundle will do) makes cross-module
            // callees resolvable: the previous per-entry engine saw only that
            // module + the prelude, so every cross-module Call rejected its
            // caller as "call->unresolved" — measured 26% IL coverage (6.8%
            // among cross-module callers) on a real 39-module corpus bundle.
            PrologEngine? warmEngine = null;
            HashSet<int>? bytecodeShipped = null;
            if (includeCompiledIl && effective.Any(en => en.CompiledIl is null))
            {
                warmEngine = BuildWarmEngine(effective, bundle.EngineLibraries, bundle.ArityCompat);
                bytecodeShipped = BytecodeAtRunTime(effective, warmEngine);
                // Stable-dynamic census — the link-time calleeMap only ever
                // sees a dynamic predicate's hollow trampoline (the compiler
                // peels its clauses into DynamicSeeds), so the CP-free stats
                // can't classify with-rules vs fact-only dynamics from
                // bytecode. Feed the split from the warm engine's rehydrated
                // clause store instead.
                foreach (int fid in warmEngine.DynamicFunctorsWithClauses())
                {
                    bool rules = false;
                    foreach (var c in warmEngine.DynamicClausesFor(fid))
                        if (c.Kind == Shumway.Compiler.Ast.ClauseKind.Rule) { rules = true; break; }
                    if (rules)
                    {
                        Shumway.Compiler.Il.IlPredicateCompiler.CpFreeGuardStats
                            .DynamicFidsWithRules[fid] = 1;
                        Shumway.Compiler.Il.IlPredicateCompiler.CpFreeGuardStats.DynPoolRules++;
                    }
                    else
                    {
                        Shumway.Compiler.Il.IlPredicateCompiler.CpFreeGuardStats.DynPoolFacts++;
                    }
                }
            }
            // ADR-049: a wake hands the activation to the bytecode of the
            // predicates in bytecodeEntered, which may be another entry's; the
            // strip waits until every entry has compiled.
            var stripSets = new HashSet<int>?[effective.Length];
            var bytecodeEntered = new HashSet<int>();
            for (int i = 0; i < effective.Length; i++)
            {
                byte[]? compiledBytecode = effective[i].CompiledBytecode;
                byte[]? compiledIl = effective[i].CompiledIl;
                byte[]? compiledIlPatches = effective[i].CompiledIlPatches;
                if (includeCompiledBytecode && compiledBytecode is null)
                    compiledBytecode = CompileEntryToBytes(effective[i].Source);
                byte[]? compiledIlEntries = effective[i].CompiledIlEntries;
                // The baked prelude is IL-compiled like any other entry. Its
                // static predicates (member, maplist, sort, catch/forall, the
                // tabling/WFS drivers, the $call_* meta helpers) region-compile;
                // its dynamic predicates ($tbl_*, attribute_goals/4, $wfs_mode)
                // are excluded by the IL compiler (enter_dynamic layout) and stay
                // Tier-0 trampolines, so --strip-wam keeps exactly their WAM. The
                // prelude's IL codegen is validated WAM-vs-IL by
                // PreludeIlDifferentialTests + the full suite under promotion.
                if (includeCompiledIl && compiledIl is null && Shumway.Core.RuntimeCaps.SupportsRuntimeCodegen)
                {
                    _lastPatchTableBytes = null;
                    _lastEntriesTableBytes = null;
                    _lastIlFunctorIds = null;
                    _lastPrunableFids = null;
                    _lastBytecodeEntered = null;
                    // Each entry emits only its own predicates (T7 dedup: the
                    // prelude ships once, in the $prelude entry; user modules
                    // once each, in theirs) while resolving calls against the
                    // shared warm engine's whole-bundle map. ADR-061: with
                    // continuation methods there are no regions, so no prune.
                    compiledIl = CompileEntryToIl(effective[i],
                        Shumway.Compiler.Il.IlPredicateCompiler.CpsMode ? null : regionPruneSeeds,
                        warmEngine!, bytecodeShipped!, stripWam);
                    compiledIlPatches = _lastPatchTableBytes;
                    compiledIlEntries = _lastEntriesTableBytes;
                    if (_lastBytecodeEntered is not null) bytecodeEntered.UnionWith(_lastBytecodeEntered);
                    // --strip-wam: drop the redundant WAM bodies. Two sets, both now safe
                    //:
                    //  • STANDALONE-IL predicates (_lastIlFunctorIds) — each has its own IL
                    //    delegate; every by-fid path (CallIl, meta-call via the
                    //    marker alias, and catch-recovery via the Run() marker fix)
                    //    reaches the IL, never the WAM.
                    //  • absorbed-only region members (_lastPrunableFids) — no standalone
                    //    form, but each region method publishes its members' entry cursors
                    //    (RegionCursorKind.MemberEntry → IlPersistedEntry.RegionMembers), and
                    //    LoadBundle aliases the member's functor to
                    //    EncodeResumeMarker(rootFid, entryCursor) — so a by-fid call (a
                    //    top-level query, a meta-call through a user meta-predicate, a catch
                    //    recovery) dispatches into the owning region at the member's entry.
                    //    This is what the incident (Blint --exe --goal main:
                    //    existence_error(main/1) / startPc out of range) was missing.
                    if (stripWam && compiledBytecode is not null)
                    {
                        var stripSet = new HashSet<int>();
                        if (_lastIlFunctorIds is not null) stripSet.UnionWith(_lastIlFunctorIds);
                        if (_lastPrunableFids is not null) stripSet.UnionWith(_lastPrunableFids);
                        if (stripSet.Count > 0) stripSets[i] = stripSet;
                    }
                }
                effective[i] = new BundleEntry(
                    effective[i].ModuleName,
                    effective[i].Source,
                    compiledBytecode,
                    compiledIl,
                    effective[i].Defined,
                    compiledIlPatches,
                    compiledIlEntries,
                    effective[i].DynamicSeeds,
                    effective[i].NativeBlocks,
                    // Carry the native-interop metadata and the operator
                    // defs through on the --with-compiled-il path — this
                    // rebuild must not drop them.
                    effective[i].NativeFunctions,
                    effective[i].NativeDecls,
                    effective[i].Operators,
                    // ADR-038 — carry export-qualification + import table too.
                    isExportQualified: effective[i].IsExportQualified,
                    exports: effective[i].Exports,
                    imports: effective[i].Imports,
                    dialect: effective[i].Dialect,
                    clauseTerms: effective[i].ClauseTerms,
                    flags: effective[i].Flags,
                    initializationGoals: effective[i].InitializationGoals,
                    metaPredicates: effective[i].MetaPredicates);
            }
            for (int i = 0; i < effective.Length; i++)
            {
                if (stripSets[i] is not { } stripSet) continue;
                stripSet.ExceptWith(bytecodeEntered);
                if (stripSet.Count > 0)
                    effective[i] = effective[i].WithCompiledBytecode(
                        StripIlBodies(effective[i].CompiledBytecode!, stripSet));
            }
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(BundleFormat.Magic);
        bw.Write((uint)BundleFormat.CurrentVersion);
        // First body field: the producing Shumway. Must stay identical to
        // ShmoLinker.SerialiseBundle — the .shum has two writers and they are
        // required to emit the same layout.
        BundleFormat.WriteGeneratorVersion(bw);
        bw.Write(bundle.ArityCompat);
        bw.Write((uint)effective.Length);
        foreach (var entry in effective)
        {
            WriteLengthPrefixedUtf8(bw, entry.ModuleName);
            WriteLengthPrefixedUtf8(bw, entry.Source);
            byte[] compiled = entry.CompiledBytecode ?? Array.Empty<byte>();
            bw.Write((uint)compiled.Length);
            bw.Write(compiled);
            byte[] compiledIl = entry.CompiledIl ?? Array.Empty<byte>();
            bw.Write((uint)compiledIl.Length);
            bw.Write(compiledIl);
            // Per-predicate visibility metadata. Empty list is fine —
            // the source-less load path only fires when this is non-empty
            // and Source is stripped.
            bw.Write((uint)entry.Defined.Count);
            foreach (var d in entry.Defined)
            {
                WriteLengthPrefixedUtf8(bw, d.Indicator.Name);
                bw.Write((uint)d.Indicator.Arity);
                bw.Write((byte)d.Visibility);
            }
            // IL patch table + per-method entries table.
            // Both always emitted (even empty) so layout stays positional.
            byte[] patches = entry.CompiledIlPatches ?? Array.Empty<byte>();
            bw.Write((uint)patches.Length);
            bw.Write(patches);
            byte[] ilEntries = entry.CompiledIlEntries ?? Array.Empty<byte>();
            bw.Write((uint)ilEntries.Length);
            bw.Write(ilEntries);
            // Dynamic seeds trailer.
            bw.Write((uint)entry.DynamicSeeds.Count);
            foreach (var seed in entry.DynamicSeeds)
            {
                WriteLengthPrefixedUtf8(bw, seed.Indicator.Name);
                bw.Write((uint)seed.Indicator.Arity);
                bw.Write(seed.Multifile);
                bw.Write((uint)seed.EncodedClauses.Count);
                foreach (var enc in seed.EncodedClauses)
                {
                    bw.Write((uint)enc.Length);
                    bw.Write(enc);
                }
            }
            // Native-blocks trailer (ADR-022).
            WriteNativeBlocks(bw, entry.NativeBlocks);
            WriteNativeInterop(bw, entry.NativeFunctions, entry.NativeDecls);
            WriteOperators(bw, entry.Operators);
            WriteFlags(bw, entry.Flags);
            WriteInitializationGoals(bw, entry.InitializationGoals);
            WriteExportQualification(bw, entry);
        }
        // Foreign-assemblies trailer after the
        // per-entry payloads. Pre-V5 readers stop after the last
        // entry and never see this section.
        bw.Write((uint)bundle.ForeignAssemblies.Count);
        foreach (var name in bundle.ForeignAssemblies)
            WriteLengthPrefixedUtf8(bw, name);
        // ADR-024 native-libraries trailer (--native-dll).
        bw.Write((uint)bundle.NativeLibraries.Count);
        foreach (var name in bundle.NativeLibraries)
            WriteLengthPrefixedUtf8(bw, name);
        // Save-state snapshot trailer. A
        // regular shumway-link / shumway-compile bundle writes
        // snapshotPresent=0 (one byte) and stops; PrologEngine.SaveState
        // writes snapshotPresent=1 and the consult-history + dynamic-
        // clauses payload that lets RestoreState rebuild the engine.
        if (bundle.Snapshot is { } snap)
        {
            bw.Write((byte)1);
            bw.Write((byte)(snap.DynamicOnly ? 1 : 0));
            bw.Write((uint)snap.Sources.Count);
            foreach (var src in snap.Sources)
            {
                bw.Write((byte)((src.Nested ? 1 : 0) | (src.Reconsult ? 2 : 0) | (src.IntoModule ? 4 : 0)));
                WriteLengthPrefixedUtf8(bw, src.Path ?? "");
                WriteLengthPrefixedUtf8(bw, src.Module ?? "");
                WriteLengthPrefixedUtf8(bw, src.Text);
            }
            bw.Write((uint)snap.Dynamics.Count);
            foreach (var seed in snap.Dynamics)
            {
                WriteLengthPrefixedUtf8(bw, seed.Owner ?? "");
                WriteLengthPrefixedUtf8(bw, seed.Indicator.Name);
                bw.Write((uint)seed.Indicator.Arity);
                bw.Write((uint)seed.EncodedClauses.Count);
                foreach (var enc in seed.EncodedClauses)
                {
                    bw.Write((uint)enc.Length);
                    bw.Write(enc);
                }
            }
        }
        else
        {
            bw.Write((byte)0);
        }
        // Librarian archive trailer (shumway-lib): verbatim .shmo objects.
        // 0 for everything except a librarian-assembled archive — mirrors
        // ShmoLinker.SerialiseBundle exactly so a bundle round-trips through
        // either writer identically.
        bw.Write((uint)bundle.ArchiveMembers.Count);
        foreach (var member in bundle.ArchiveMembers)
        {
            WriteLengthPrefixedUtf8(bw, member.FileName);
            bw.Write((uint)member.ShmoBytes.Length);
            bw.Write(member.ShmoBytes);
        }
        // Wasm-modules trailer (shumway-link --wasm): opaque relocatable
        // modules. Mirrors ShmoLinker.SerialiseBundle exactly.
        bw.Write((uint)bundle.WasmModules.Count);
        foreach (var module in bundle.WasmModules)
        {
            bw.Write((uint)module.Length);
            bw.Write(module);
        }
        // Engine-libraries trailer: the engine's own libraries the code
        // calls. Mirrors ShmoLinker.SerialiseBundle exactly.
        bw.Write((uint)bundle.EngineLibraries.Count);
        foreach (var name in bundle.EngineLibraries)
            WriteLengthPrefixedUtf8(bw, name);
        // Dynamic-libraries trailer (ADR-075, decision 5). Mirrors
        // ShmoLinker.SerialiseBundle exactly.
        bw.Write((uint)bundle.DynamicLibraries.Count);
        foreach (var lib in bundle.DynamicLibraries)
        {
            WriteLengthPrefixedUtf8(bw, lib.Name);
            bw.Write((uint)lib.Uses.Count);
            foreach (var use in lib.Uses)
            {
                WriteLengthPrefixedUtf8(bw, use.Module);
                WriteLengthPrefixedUtf8(bw, use.Name);
                bw.Write((uint)use.Arity);
            }
        }
        bw.Flush();
        // compress the body (everything after magic+version).
        return BundleFormat.FinalizeImage(ms.ToArray(), bundle.Recipe);
    }

    /// <summary>Compiles <paramref name="entry"/>'s source through the WAM
    /// pipeline, then through
    /// <see cref="Shumway.Compiler.Il.PersistedIlBuilder"/> to produce a
    /// .NET assembly containing one static method per IL-eligible
    /// predicate. The resulting .dll bytes embed into the bundle and the
    /// load path uses them to bind <c>PredicateDelegate</c>s without
    /// re-running the IL pipeline at consult time.</summary>
    /// <summary>Builds the shared warm
    /// engine every entry's IL compile resolves against: all bytecode-backed
    /// entries load exactly as the runtime <c>LoadBundle</c> would; legacy
    /// source-only entries (hand-built test bundles) are consulted. The
    /// per-entry engine this replaces saw only that module + the prelude, so
    /// every cross-module <c>Call</c> rejected its caller as
    /// call-&gt;unresolved.</summary>
    private static Shumway.Embedding.PrologEngine BuildWarmEngine(BundleEntry[] entries,
        IReadOnlyList<string> engineLibraries, bool arityCompat)
    {
        Shumway.Builtins.StandardBuiltins.EnsureRegistered();
        var bare = new List<BundleEntry>();
        var sources = new List<(string Module, string Text)>();
        foreach (var e in entries)
        {
            // Prefer the compiled bytecode (the .shmo) over re-consulting the
            // source: it is the ground truth that (a) ships in the bundle,
            // (b) the runtime LoadBundle dispatches against, and (c) the
            // linker's dead-region analysis decodes (the Stage-9d lesson).
            // Without its initialization goals: they run where the bundle
            // loads, never where it is built.
            if (e.CompiledBytecode is not null && e.Defined.Count > 0)
                bare.Add(new BundleEntry(
                    e.ModuleName, source: "", compiledBytecode: e.CompiledBytecode,
                    compiledIl: null, defined: e.Defined,
                    compiledIlPatches: null, compiledIlEntries: null,
                    dynamicSeeds: e.DynamicSeeds,
                    nativeBlocks: e.NativeBlocks,
                    nativeFunctions: e.NativeFunctions,
                    nativeDecls: e.NativeDecls,
                    operators: e.Operators,
                    isExportQualified: e.IsExportQualified,
                    exports: e.Exports, imports: e.Imports,
                    dialect: e.Dialect, clauseTerms: e.ClauseTerms, flags: e.Flags,
                    metaPredicates: e.MetaPredicates));
            else if (!string.IsNullOrEmpty(e.Source))
                sources.Add((e.ModuleName, e.Source));
        }
        // A bundle that bakes the prelude runs on that prelude, not on the
        // engine's own: its helper predicates ($prelude$$shum_disj_N) are numbered
        // by the compile that made them, and compiled code names them.
        Shumway.Embedding.PrologEngine engine;
        // The engine libraries the code calls load first, as at run time.
        // An arity program loads as one: what it replaces of the prelude is
        // its own here too (ADR-059, Arity amendment).
        var warm = new Bundle(bare, foreignAssemblies: null, snapshot: null,
            engineLibraries: engineLibraries, arityCompat: arityCompat);
        if (bare.Any(e => e.ModuleName == Prelude.ModuleName))
            engine = Shumway.Embedding.PrologEngine.FromBundle(warm);
        else
        {
            engine = new Shumway.Embedding.PrologEngine();
            if (bare.Count > 0 || engineLibraries.Count > 0) engine.LoadBundle(warm);
        }
        // Under the entry's name, as LoadBundle consults it: the IL compiled
        // against this engine calls what the loaded program defines (a
        // module-less entry's predicates and control helpers are the entry's).
        foreach (var (module, text) in sources)
            engine.ConsultStringInner(text, recordInHistory: true, moduleNameFallback: module);
        engine.Query("true.");
        return engine;
    }

    /// <summary>ADR-049: the functors whose bytecode an engine that loads the
    /// bundle will have under that functor, which is where a wake in compiled
    /// code may hand the activation: what the bytecode-backed entries carry,
    /// and what the warm engine consulted (its own prelude, and the entries
    /// that are only source, which the loading engine consults too). Not the
    /// control helpers of what is consulted ($shum_disj_N, $shum_neg_N): each consult
    /// numbers its own.</summary>
    private static HashSet<int> BytecodeAtRunTime(BundleEntry[] entries, PrologEngine warmEngine)
    {
        var fids = new HashSet<int>();
        foreach (var e in entries)
            if (e.CompiledBytecode is not null && e.Defined.Count > 0)
                foreach (var pred in CompiledModuleCodec.Decode(e.CompiledBytecode).Predicates)
                    if (pred.Bytecode.Length > 0) fids.Add(pred.FunctorId);
        // The warm engine's prelude is consulted, or installed from its bundle.
        var own = new List<int>(warmEngine.StaticPredicateCache.Keys);
        if (warmEngine._precompiledModules.TryGetValue(Prelude.ModuleName, out var prelude))
            foreach (var pred in prelude.Predicates)
                if (pred.Bytecode.Length > 0) own.Add(pred.FunctorId);
        foreach (int fid in own)
        {
            var (atomId, _) = Shumway.Core.FunctorTable.Lookup(fid);
            string name = Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "";
            if (!IsControlHelper(name)) fids.Add(fid);
        }
        return fids;
    }

    // A helper of a consulted clause, bare or in a module. Not a query's.
    private static bool IsControlHelper(string name)
        => Shumway.Core.GeneratedNames.HelperKind(name) is not null
           && !Shumway.Core.GeneratedNames.IsOfQuery(name);

    // The assemblies of the engine's builtins, which persisted IL calls directly:
    // they load wherever a bundle does. A host's builtin travels by name.
    private static readonly HashSet<System.Reflection.Assembly> EngineBuiltinAssemblies = new()
    {
        typeof(Shumway.Builtins.BuiltinsRegistry).Assembly, typeof(BundleWriter).Assembly,
    };

    private static byte[] CompileEntryToIl(BundleEntry entry,
        IReadOnlyCollection<(string Module, PredicateRef Pred)>? regionPruneSeeds,
        Shumway.Embedding.PrologEngine engine, ISet<int> bytecodeShipped, bool stripWam)
    {
        // `engine` is the shared whole-bundle warm engine (BuildWarmEngine).
        // Pull every predicate it knows: static (consulted source),
        // dynamic, precompiled (bytecode entries). This
        // is the callee map — cross-module calls resolve against it; the
        // entry's own predicates (emitOnly below) are what actually emits.
        var predicates = new Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>();
        foreach (var (fid, pred) in engine.StaticPredicateCache)
            predicates[fid] = pred;
        foreach (var (fid, pred) in engine.DynamicPredicateCache)
            predicates[fid] = pred;
        foreach (var (fid, pred) in engine.PrecompiledStaticPredicates)
            predicates[fid] = pred;

        // The emit set — this entry's own predicates (each predicate ships IL
        // exactly once, in its defining entry; the T7 prelude dedup falls out
        // of this too). Three cases:
        //  * a bytecode-backed entry emits its decoded fids plus its dynamic
        //    seeds' fids. The baked $prelude entry is one: the warm engine
        //    loaded it (BuildWarmEngine), so its helpers ($prelude$$shum_disj_N /
        //    $shum_neg_N) are the ones the bundle ships;
        //  * a $prelude entry without bytecode emits the prelude-owned set by
        //    name (a "$prelude$…" name, or a bare indicator from the compiled
        //    prelude object's public/dynamic set);
        //  * a legacy source-only entry (hand-built test bundles) emits
        //    everything except the prelude-owned set.
        var emitOnly = new HashSet<int>();
        var preludeBare = new HashSet<(string, int)>();
        foreach (var d in ShmoLinker.PreludeObject.Defined)
            if (d.Visibility != PredicateVisibility.Local)
                preludeBare.Add((d.Indicator.Name, d.Indicator.Arity));
        bool IsPreludeOwned(int fid)
        {
            var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
            string name = Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "";
            return name.StartsWith(Prelude.ModuleName + "$", StringComparison.Ordinal)
                || preludeBare.Contains((name, arity));
        }
        if (entry.CompiledBytecode is not null && entry.Defined.Count > 0)
        {
            foreach (var p in CompiledModuleCodec.Decode(entry.CompiledBytecode).Predicates)
                emitOnly.Add(p.FunctorId);
            foreach (var seed in entry.DynamicSeeds)
                emitOnly.Add(Shumway.Core.FunctorTable.Intern(
                    Shumway.Core.AtomTable.Intern(seed.Indicator.Name, permanent: true).Id,
                    seed.Indicator.Arity));
        }
        else if (entry.ModuleName == Prelude.ModuleName)
        {
            foreach (int f in predicates.Keys)
                if (IsPreludeOwned(f)) emitOnly.Add(f);
        }
        else
        {
            foreach (int f in predicates.Keys)
                if (!IsPreludeOwned(f)) emitOnly.Add(f);
        }

        // ADR-023 — bake the persisted IL for `:- dynamic`/`:- visible`
        // predicates that ship with clauses. Replace each one's enter_dynamic
        // chain (which the IL compiler can't emit, and which would be a
        // non-evictable snapshot if it could) with its static-style snapshot —
        // exactly what BuildDynamicSnapshot produces at runtime, from the
        // rewrite caches the Query("true.") warm-up above built, or rewritten
        // for the snapshot when a setup left a predicate's compile as it was.
        // At load the snapshot delegate is registered into IlPromotion._delegates
        // [fid] (RegisterBoundDelegate) — the same slot a runtime-built snapshot
        // uses — so the predicate runs as IL from the first call with no runtime
        // promotion (the --exe / AOT win), and the first assert/retract evicts it
        // (EvictDelegate) and the live dynamic chain takes over. A dynamic
        // predicate with no clauses (runtime-assert-only) has no snapshot and
        // stays Tier-0 — drop its enter_dynamic body so it is never persisted.
        var dynamicSnapshotFids = new HashSet<int>();
        // Every dynamic predicate that has clauses — not just DynamicPredicateCache,
        // which skips pool-literal (float) predicates. Snapshotting straight from
        // the dynamic store covers dynamics with float literals too.
        var dynFids = new HashSet<int>(engine.DynamicPredicateCache.Keys);
        foreach (var f in engine.DynamicFunctorsWithClauses()) dynFids.Add(f);
        foreach (var fid in dynFids)
        {
            // BuildPersistableDynamicSnapshot returns null when the snapshot has
            // no clauses or references a string/float/bigint literal not already in
            // the bundle's pools (those are index-addressed and would mis-read at
            // runtime). When it returns a snapshot, replace the enter_dynamic body
            // with it so the IL compiler bakes it. When null, leave the original
            // entry exactly as it was before this pass — it is the enter_dynamic
            // form the IL compiler already declines (so it is never baked), and
            // removing it would shrink the calleeMap other predicates compile
            // against.
            // ADR-041, fact tables: a predicate of facts alone is answered
            // from its table where the bundle loads, by the callers compiled
            // here too: it keeps its enter_dynamic form, which they ask at
            // their sites.
            if (engine.IsOfFactsAlone(fid)) continue;
            var snap = engine.BuildPersistableDynamicSnapshot(fid);
            if (snap is not null)
            {
                predicates[fid] = snap;
                dynamicSnapshotFids.Add(fid);
            }
        }

        // A dynamic predicate's snapshot body calls the MetaTransform helpers
        // ($shum_disj_N / $shum_neg_N / ...) the warm engine's Query("true.") minted for
        // its clauses' control constructs. Those helpers are query-region
        // predicates — not in the entry's decoded bytecode, so the emitOnly
        // rules above leave them out and the baked snapshot's calls dangle at
        // runtime (existence_error). Their fids never collide with the runtime
        // re-transform's own helpers (arity + number differ), so baking them
        // here — reachable from any snapshot — makes the snapshot self-contained.
        {
            var work = new Queue<int>(dynamicSnapshotFids);
            var seen = new HashSet<int>(dynamicSnapshotFids);
            while (work.Count > 0)
            {
                if (!predicates.TryGetValue(work.Dequeue(), out var p)) continue;
                foreach (var cs in p.CallSites)
                {
                    int cf = cs.CalleeFunctorId;
                    if (!seen.Add(cf)) continue;
                    var (caid, _) = Shumway.Core.FunctorTable.Lookup(cf);
                    string cn = Shumway.Core.AtomTable.GetById(caid)?.Name ?? "";
                    if (Shumway.Core.GeneratedNames.HelperKind(cn)
                            is "disj" or "neg" or "once" or "ign" or "catchgoal" or "cutb"
                        && predicates.ContainsKey(cf))
                    {
                        emitOnly.Add(cf);
                        work.Enqueue(cf);
                    }
                }
            }
        }
        // Stage 9b-3 / 9c / 9d: compute the dead-region prune set here, over the exact
        // calleeMap the IL compile is about to use (`predicates` — the warm-up engine's
        // full set: user module + prelude + every reached callee). The linker's per-module
        // analysis (it decodes only the entry's own .shmo bytecode) diverged from this under
        // the region budget — the two absorbed different members, so an "absorbed-only"
        // predicate could be cross-region-called-by-fid in the real compile and break once
        // its WAM was stripped (§9d). Running the prune where the real region membership is
        // decided closes that gap. Absorbed-only predicates get no standalone IL (skipped in
        // Build) and their WAM is strippable (ToBytes). The seeds come from the linker (the
        // externally-reachable by-name-callable set); we resolve them against this engine's
        // functor table.
        HashSet<int>? prunableFids = null;
        var savedForcedRoots = Shumway.Compiler.Il.IlPredicateCompiler.RegionForcedRootFids;
        // Region membership stays scoped to
        // this entry's own predicates: with the whole bundle in the map, a
        // region could otherwise absorb a cross-module callee's body into
        // this entry. Set for both the prune analysis below and the Build
        // emit, so the two see identical region membership (the /
        // Stage-9d analysis↔compile consistency requirement).
        var savedScope = Shumway.Compiler.Il.IlPredicateCompiler.RegionMemberScopeFids;
        Shumway.Compiler.Il.IlPredicateCompiler.RegionMemberScopeFids = emitOnly;
        // A root alone as a region of one is the persisted build's own choice
        // (off: the tail costs a bundle more than its utilities gain), decided
        // here so the prune analysis and the emit see the same regions.
        var savedOneMember = Shumway.Compiler.Il.IlPredicateCompiler.OneMemberRegionsOverride;
        Shumway.Compiler.Il.IlPredicateCompiler.OneMemberRegionsOverride =
            Shumway.Compiler.Il.IlPredicateCompiler.OneMemberRegionsPersisted;
        // The literals each predicate's ids index, for the prune analysis and
        // the emit alike: a region is planned with the pools its emission reads.
        Shumway.Compiler.Il.IlPredicateCompiler.LiteralPoolSet PoolsOf(int fid) => new(
            engine.FloatPoolForFid(fid), engine.ImagePoolForFid(fid), engine.StringPoolForFid(fid));
        if (regionPruneSeeds is not null && predicates.Count > 0)
        {
            var byName = new Dictionary<(string, int), int>();
            foreach (int fid in predicates.Keys)
            {
                var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
                byName[(Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "", arity)] = fid;
            }
            var seedFids = ShmoLinker.ResolveSeedFids(regionPruneSeeds, byName);
            var ic = new Shumway.Compiler.Il.IlPredicateCompiler();
            long minSaving = long.TryParse(
                System.Environment.GetEnvironmentVariable("SHUMWAY_REGION_ROOT_MINSAVE"),
                out var ms) ? ms : 64;
            // analysis↔emit scope consistency (the §9d requirement,
            // one level deeper). Region membership is gated per entry at emit
            // time (RegionMemberScopeFids = emitOnly): entry E's roots absorb
            // only E's predicates. But this analysis walks the bundle-wide
            // graph, so a root emitted by another entry (preltest's `main/0`
            // during the $prelude entry's prune) must absorb nothing here —
            // with the scope set to E, RegionMemberFids would let that foreign
            // root absorb E's own predicates (`sum_list/2` "absorbed" into a
            // main-region that the other entry's emit never builds that way),
            // classifying them absorbed-only and stripping their WAM + IL with
            // no alias: existence_error in the shipped bundle. A foreign root
            // is a singleton: its calls into E are real by-fid trampolines.
            // So is a root the emit takes no method of: it absorbs nothing.
            var persisted = new HashSet<int>();
            foreach (int f in emitOnly)
            {
                if (!predicates.TryGetValue(f, out var candidate)) continue;
                var prevPools = Shumway.Compiler.Il.IlPredicateCompiler.BeginPools(PoolsOf(f));
                try
                {
                    if (Shumway.Compiler.Il.PersistedIlBuilder.CanPersist(candidate, predicates))
                        persisted.Add(f);
                }
                finally { Shumway.Compiler.Il.IlPredicateCompiler.EndPools(prevPools); }
            }
            System.Collections.Generic.IReadOnlyCollection<int> MembersForAnalysis(
                int f, System.Collections.Generic.ISet<int>? ex) =>
                persisted.Contains(f)
                    ? ic.RegionMemberFids(predicates[f], predicates, ex, PoolsOf)
                    : new[] { f };
            ic.WarmRegionCosts(predicates, PoolsOf);
            var forcedRoots = Shumway.Compiler.Il.RegionRootSelector.ComputeForcedRoots(
                predicates.Keys,
                (f, ex) => MembersForAnalysis(f, ex),
                f => predicates.TryGetValue(f, out var p) ? p.Bytecode.Length : 0,
                minSaving);
            // A dynamic snapshot must be a standalone region method so its
            // delegate lands at IlPromotion._delegates[fid] for OnDispatch +
            // eviction; never let it be absorbed into a caller's region (that
            // would bypass the live dynamic dispatch / mutability).
            forcedRoots.UnionWith(dynamicSnapshotFids);
            var regionReachable = Shumway.Compiler.Il.RegionReachability.TrampolineReachable(
                predicates, seedFids,
                fid => MembersForAnalysis(fid, forcedRoots));
            var fullReachable = Shumway.Compiler.Il.RegionReachability.TrampolineReachable(
                predicates, seedFids, fid => new[] { fid });
            var pruned = new HashSet<int>();
            foreach (int f in fullReachable)
                if (!regionReachable.Contains(f)) pruned.Add(f);
            // No meta-call rescue is needed here: Every absorbed member is
            // fid-resolvable into its region method via CurrentFunctorAddresses
            // (the member-entry aliases), so a meta-call / top-level /
            // catch-recovery call to a pruned member dispatches correctly
            // without a standalone form.
            prunableFids = pruned;
            DiagPrune(entry.ModuleName, predicates.Count, seedFids.Count,
                forcedRoots.Count, regionReachable.Count, fullReachable.Count,
                pruned.Count);
            DiagPruneSet(entry.ModuleName, pruned);
            // The Stage-9c promotions must hold during the IL compile below, so the regions
            // Build emits match the membership the prune assumed. Restored after Build.
            Shumway.Compiler.Il.IlPredicateCompiler.RegionForcedRootFids = forcedRoots;
        }
        // Caches still empty? Fall through to an empty assembly
        // (the load path simply finds no methods to bind).
        //
        // bundle region policy lives here, not in the runtime
        // default: a persisted bundle region-compiles only when it also
        // prunes (regionPruneSeeds present). Region-compiling all-as-roots
        // without the prune bakes every absorbed member into every region
        // that pulls it (measured 2.3× bundle bloat). The
        // runtime default (IlPredicateCompiler.RegionCompile, now on) is
        // deliberately overridden for the persisted build either way so a
        // direct ToBytes caller gets the same bundle regardless of the
        // process-wide toggle. THREAD-LOCAL override, not a flip of the
        // process default: an engine promoting a predicate on another thread
        // mid-build must keep compiling with the runtime settings (the
        // region-ambient statics are per-thread for the same reason).
        bool? savedRegionCompile = Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride;
        Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride = regionPruneSeeds is not null;
        // ADR-022 item 2 (stage C) — inline this module's native blocks into the
        // persisted IL. The build engine carries the block table (rehydrated from
        // the bundle's NativeBlocks at LoadBundle); a block's interop functions are
        // resolved against the build engine's interop class (auto-discovered
        // `Shumway.Native.Interop`, or whatever was registered). When interop isn't
        // available at build the inliner declines and the call stays a `$native_run`
        // dispatch, which the loaded engine runs via the runtime delegate.
        var prevInline = Shumway.Compiler.Il.IlPredicateCompiler.BeginNativeInline(
            engine.GetNativeInlineContext());
        // A bundle of an arity_compat program is compiled for the mode: the
        // engine it is built in has the mode on.
        var prevGuard = Shumway.Compiler.Il.IlPredicateCompiler.BeginBuiltinGuard(
            engine.Flags.ArityCompat ? ArityPredicates.IsGuarded : null);
        byte[] dllBytes;
        System.Collections.Generic.IReadOnlyList<Shumway.Compiler.Il.PersistedIlBuilder.Entry> persistedEntries;
        System.Collections.Generic.IReadOnlyList<Shumway.Compiler.Il.IlPatchSite> patches;
        try
        {
            (dllBytes, persistedEntries, patches) = Shumway.Compiler.Il.PersistedIlBuilder.Build(
                "ShumwayCompiledIl_" + SanitiseModuleName(entry.ModuleName),
                predicates, prunableFids,
                PoolsOf,
                emitOnly: emitOnly,
                bytecodeShipped: bytecodeShipped,
                // Without --strip-wam every predicate keeps its bytecode, and
                // the loader's worker compiles its method when it is hot.
                compiledByWorker: !stripWam,
                builtinAssemblies: EngineBuiltinAssemblies);
        }
        finally
        {
            Shumway.Compiler.Il.IlPredicateCompiler.RegionCompileOverride = savedRegionCompile;
            Shumway.Compiler.Il.IlPredicateCompiler.RegionForcedRootFids = savedForcedRoots;
            Shumway.Compiler.Il.IlPredicateCompiler.RegionMemberScopeFids = savedScope;
            Shumway.Compiler.Il.IlPredicateCompiler.OneMemberRegionsOverride = savedOneMember;
            Shumway.Compiler.Il.IlPredicateCompiler.EndBuiltinGuard(prevGuard);
            Shumway.Compiler.Il.IlPredicateCompiler.EndNativeInline(prevInline);
        }
        // Stash the patch table the LoadBundle path needs to
        // overwrite each build-time atom/functor id sentinel with the
        // runtime-process equivalent. Plus the per-method (name, arity)
        // table so LoadBundle can register each delegate under the
        // runtime functor id (interning the name in the current
        // process), rather than the build-time id baked into the method
        // name. Carried alongside the .dll bytes in side channels —
        // see <see cref="BundleEntry.CompiledIlPatches"/> and
        // <see cref="BundleEntry.CompiledIlEntries"/>.
        _lastPatchTableBytes = Shumway.Compiler.Il.IlPatchSiteCodec.Encode(patches);
        var persistedEntryList = new List<Shumway.Compiler.Il.IlPersistedEntry>(persistedEntries.Count);
        foreach (var pe in persistedEntries)
        {
            persistedEntryList.Add(new Shumway.Compiler.Il.IlPersistedEntry
            {
                Slot = pe.DelegateSlot,
                Name = pe.FunctorName.Contains('/')
                    ? pe.FunctorName.Substring(0, pe.FunctorName.IndexOf('/'))
                    : pe.FunctorName,
                Arity = pe.Arity,
                MethodName = pe.MethodName,
                IndexGraph = pe.IndexGraph,
                RegionMembers = pe.RegionMembers,
                Cps = pe.Cps,
                Wakes = pe.Wakes,
                Cost = pe.Cost,
                Tries = pe.Tries,
                SnapshotClauses = pe.SnapshotClauses,
                SnapshotAlternatives = pe.SnapshotAlternatives,
                Parts = pe.Parts,
            });
        }
        _lastEntriesTableBytes = Shumway.Compiler.Il.IlPersistedEntryCodec.Encode(persistedEntryList);
        var entered = new HashSet<int>();
        foreach (var pe in persistedEntries) entered.UnionWith(pe.BytecodeEntered);
        _lastBytecodeEntered = entered;

        // --strip-wam: record the functor ids whose WAM body may be dropped —
        // those that received a self-contained IL delegate. A WAM-backed
        // indexed-dispatch predicate reads its WAM lazily on
        // first call, so it keeps its body.
        var stripFids = new HashSet<int>(persistedEntries.Count);
        foreach (var pe in persistedEntries)
            // ADR-023 — never strip a dynamic predicate's WAM: its enter_dynamic
            // chain (rebuilt from the rehydrated clauses) is the mutable truth the
            // engine evicts back to on the first assert/retract.
            if (pe.Strippable && !dynamicSnapshotFids.Contains(pe.FunctorId))
                stripFids.Add(pe.FunctorId);
        _lastIlFunctorIds = stripFids;

        // A method the emit gave up on absorbed nothing: only a predicate some
        // method does hold may lose its bytecode.
        if (prunableFids is not null)
        {
            var held = new HashSet<(string, int)>();
            foreach (var pe in persistedEntries)
                if (pe.RegionMembers is not null)
                    foreach (var (name, arity, _) in pe.RegionMembers) held.Add((name, arity));
            var absorbed = new HashSet<int>();
            foreach (int f in prunableFids)
            {
                var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(f);
                if (held.Contains((Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "", arity))) absorbed.Add(f);
            }
            _lastPrunableFids = absorbed;
        }
        return dllBytes;
    }

    /// <summary>diag-build-only (<c>-p:ShumwayDiag=true</c> +
    /// <c>SHUMWAY_PRUNE_DIAG=1</c>): per-entry region-prune figures.
    /// Stripped from normal builds.</summary>
    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void DiagPrune(string moduleName, int predicates, int seedFids,
        int forcedRoots, int regionReachable, int fullReachable, int pruned)
    {
        if (System.Environment.GetEnvironmentVariable("SHUMWAY_PRUNE_DIAG") is not null)
            System.Console.Error.WriteLine(
                $"[prune-diag] module={moduleName} predicates={predicates} "
                + $"seedFids={seedFids} forcedRoots(regions)={forcedRoots} "
                + $"regionReachable={regionReachable} fullReachable={fullReachable} "
                + $"pruned(stripped)={pruned}");
    }

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void DiagPruneSet(string moduleName, HashSet<int> pruned)
    {
        if (System.Environment.GetEnvironmentVariable("SHUMWAY_PRUNE_DIAG") is null) return;
        var names = new System.Collections.Generic.List<string>();
        foreach (int f in pruned)
        {
            var (aid, ar) = Shumway.Core.FunctorTable.Lookup(f);
            names.Add($"{Shumway.Core.AtomTable.GetById(aid)?.Name}/{ar}");
        }
        System.Console.Error.WriteLine(
            $"[prune-diag] module={moduleName} pruned set: {string.Join(", ", names)}");
    }

    [System.ThreadStaticAttribute]
    private static HashSet<int>? _lastIlFunctorIds;

    /// <summary>Side-channel staging slot: the predicates whose bytecode the
    /// entry's persisted IL enters at a wake (ADR-049), kept under --strip-wam.</summary>
    [System.ThreadStaticAttribute]
    private static HashSet<int>? _lastBytecodeEntered;

    /// <summary>Side-channel staging slot (mirrors <see cref="_lastIlFunctorIds"/>): the
    /// absorbed-only predicate fids computed by <see cref="CompileEntryToIl"/> over the
    /// warm-up engine's exact calleeMap (§9d). The outer ToBytes loop unions this with
    /// <see cref="_lastIlFunctorIds"/> for the --strip-wam set.</summary>
    [System.ThreadStaticAttribute]
    private static HashSet<int>? _lastPrunableFids;

    /// <summary>Rebuilds the CompiledModule blob with the WAM bodies of every
    /// IL-promoted predicate removed (--strip-wam). The predicate stays in the
    /// entry's <c>Defined</c> metadata (so it is registered), and its IL
    /// delegate carries the body; callers reach it by functor id (CallIl for
    /// bytecode callers, the marker for IL callers), never through a
    /// WAM address — so the body is pure dead weight. JIT-only: under Native
    /// AOT the IL can't load and these predicates would be unrunnable.</summary>
    private static byte[] StripIlBodies(byte[] compiledModuleBytes, ISet<int> ilFids)
    {
        var module = CompiledModuleCodec.Decode(compiledModuleBytes);
        var kept = new List<Shumway.Compiler.Wam.CompiledPredicate>(module.Predicates.Count);
        foreach (var pred in module.Predicates)
            if (!ilFids.Contains(pred.FunctorId))
                kept.Add(pred);
        if (kept.Count == module.Predicates.Count)
            return compiledModuleBytes;   // nothing stripped
        // Every pool, the images' too (ADR-063): the kept predicates' ids
        // index them, and the loader remaps what the module brings.
        var stripped = new Shumway.Compiler.Wam.CompiledModule(
            kept, module.StringLiterals, module.FloatLiterals, module.BigIntLiterals,
            module.ImageLiterals);
        return CompiledModuleCodec.Encode(stripped);
    }

    /// <summary>Side-channel staging slot used by
    /// <see cref="CompileEntryToIl"/> to hand the patch table to the
    /// outer ToBytes loop without changing the method signature mid-
    /// refactor. The loop reads this immediately after each
    /// CompileEntryToIl call; no concurrency.</summary>
    [System.ThreadStaticAttribute]
    private static byte[]? _lastPatchTableBytes;

    [System.ThreadStaticAttribute]
    private static byte[]? _lastEntriesTableBytes;

    private static string SanitiseModuleName(string raw)
    {
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (char c in raw)
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        return sb.ToString();
    }

    /// <summary>Compiles every source-only entry through a fresh engine and
    /// runs a tiny dummy query so any unresolved-call or duplicate-public
    /// error fires. Throws on the first failure so callers (CLI / API) can
    /// surface a useful error message.
    /// entries that already carry compiled bytecode are skipped:
    /// their ground truth is the bytecode (compiled + diagnosed by
    /// ShmoCompiler / the linker, which also did the cross-entry
    /// public-uniqueness check); re-consulting their source here re-ran the
    /// whole parse + compile pipeline per entry for nothing. Hand-built
    /// source-only bundles (the case this validation exists for) still get
    /// the full consult.</summary>
    private static void ValidateOrThrow(Bundle bundle)
    {
        PrologEngine? engine = null;
        foreach (var entry in bundle.Entries)
        {
            if (entry.CompiledBytecode is not null) continue;
            // Strict: this is a build. A clause that does not parse must fail
            // it, not be skipped with a diagnostic the way a load recovers.
            engine ??= new PrologEngine { StrictConsultSyntax = true };
            engine.ConsultString(entry.Source);
        }
        // Tickle the compile-once-per-query path so unresolved references
        // and public-uniqueness collisions surface now.
        engine?.Query("true.");
    }

    /// <summary>Parses one module's source, compiles its clauses, and
    /// encodes the resulting <see cref="CompiledModule"/> into the codec's
    /// portable byte form. Mirrors the parser-then-compile pipeline that
    /// <see cref="PrologEngine.ConsultString"/> would use, minus the
    /// module-aware mangling — the bundle stores per-module compiled
    /// output and re-mangles on consult.</summary>
    private static byte[] CompileEntryToBytes(string source)
    {
        // The shared builtins need to be registered before the WAM compiler
        // can resolve calls like `is/2` and `=/2`. EnsureRegistered is
        // idempotent, so calling it from the writer doesn't disturb any
        // engine the host happens to have spun up.
        Shumway.Builtins.StandardBuiltins.EnsureRegistered();

        var clauses = new ClauseReader(new Lexer(source), OperatorTable.Default())
            .ReadAll()
            .Where(c => c.Kind != ClauseKind.Directive)
            .ToList();
        var module = new ModuleCompiler().Compile(clauses);
        return CompiledModuleCodec.Encode(module);
    }

    private static void WriteLengthPrefixedUtf8(BinaryWriter bw, string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        bw.Write((uint)bytes.Length);
        bw.Write(bytes);
    }

    /// <summary>ADR-022 — serialise one entry's native blocks. Shared by this
    /// writer and <see cref="ShmoLinker"/>'s in-line bundle serialiser so a bundle
    /// round-trips identically through either; mirrored by
    /// <see cref="BundleReader"/>.</summary>
    /// <summary>ADR-024 — serialise one entry's native-interop metadata: the
    /// <c>:- native</c> indicators and the raw <c>:- c</c> declaration text, so a
    /// source-stripped bundle restores them at load. Mirrored by
    /// <see cref="BundleReader"/> and by <see cref="ShmoLinker"/>'s in-line writer.</summary>
    internal static void WriteNativeInterop(BinaryWriter bw,
        IReadOnlyList<PredicateRef> nativeFunctions, string? nativeDecls)
    {
        bw.Write((uint)nativeFunctions.Count);
        foreach (var pr in nativeFunctions)
        {
            WriteLengthPrefixedUtf8(bw, pr.Name);
            bw.Write((uint)pr.Arity);
        }
        WriteLengthPrefixedUtf8(bw, nativeDecls ?? string.Empty);
    }

    /// <summary>ADR-038 — per-entry export-qualification: the flag, the export
    /// surface, and the resolved import table. Shared by both .shum writers (this
    /// file and the linker's inline serializer) so they stay byte-identical.</summary>
    internal static void WriteExportQualification(BinaryWriter bw, BundleEntry entry)
    {
        bw.Write(entry.IsExportQualified);
        bw.Write((uint)entry.Exports.Count);
        foreach (var p in entry.Exports)
        {
            WriteLengthPrefixedUtf8(bw, p.Name);
            bw.Write((uint)p.Arity);
        }
        bw.Write((uint)entry.Imports.Count);
        foreach (var imp in entry.Imports)
        {
            WriteLengthPrefixedUtf8(bw, imp.Pred.Name);
            bw.Write((uint)imp.Pred.Arity);
            WriteLengthPrefixedUtf8(bw, imp.Source);
        }
        // ADR-040 — the module's source dialect (null = Shumway/ISO).
        bw.Write(entry.Dialect is not null);
        if (entry.Dialect is not null) WriteLengthPrefixedUtf8(bw, entry.Dialect);
        // Clause-terms trailer: the raw static clauses for clause/2 and
        // listing/1 on a source-less load (empty under --strip).
        bw.Write((uint)entry.ClauseTerms.Count);
        foreach (var enc in entry.ClauseTerms)
        {
            bw.Write((uint)enc.Length);
            bw.Write(enc);
        }
        // ADR-056 — the module's meta_predicate templates.
        WriteTerms(bw, entry.MetaPredicates);
    }

    /// <summary>Per-entry <c>:- op/3</c> definitions,
    /// replayed into the runtime operator table at LoadBundle. Shared by
    /// both .shum writers (this file and the linker's inline serializer).</summary>
    internal static void WriteOperators(BinaryWriter bw,
        IReadOnlyList<ShmoOperatorDef> operators)
    {
        bw.Write((uint)operators.Count);
        foreach (var od in operators)
        {
            bw.Write(od.Priority);
            WriteLengthPrefixedUtf8(bw, od.Type);
            WriteLengthPrefixedUtf8(bw, od.Name);
        }
    }

    /// <summary>Per-entry <c>:- set_prolog_flag/2</c> directives, applied at
    /// LoadBundle. Shared by both .shum writers and the .shmo writer.</summary>
    internal static void WriteFlags(BinaryWriter bw, IReadOnlyList<ShmoFlagSetting> flags)
    {
        bw.Write((uint)flags.Count);
        foreach (var f in flags)
        {
            WriteLengthPrefixedUtf8(bw, f.Flag);
            WriteLengthPrefixedUtf8(bw, f.Value);
        }
    }

    /// <summary>Per-entry <c>:- initialization/1</c> goals, run at LoadBundle.
    /// Shared by both .shum writers and the .shmo writer.</summary>
    internal static void WriteInitializationGoals(BinaryWriter bw, IReadOnlyList<Shumway.Compiler.Ast.Term> goals)
        => WriteTerms(bw, goals);

    internal static void WriteTerms(BinaryWriter bw, IReadOnlyList<Shumway.Compiler.Ast.Term> terms)
    {
        bw.Write((uint)terms.Count);
        foreach (var term in terms) TermCodec.WriteTerm(bw, term);
    }

    internal static void WriteNativeBlocks(BinaryWriter bw,
        IReadOnlyList<ShmoNativeBlock> blocks)
    {
        bw.Write((uint)blocks.Count);
        foreach (var nb in blocks)
        {
            WriteLengthPrefixedUtf8(bw, nb.Name);
            WriteLengthPrefixedUtf8(bw, nb.RawText);
            bw.Write((uint)nb.Vars.Count);
            foreach (var v in nb.Vars)
            {
                WriteLengthPrefixedUtf8(bw, v.Name);
                bw.Write((byte)v.Kind);
                bw.Write((byte)v.Mode);
            }
            // ADR-022 — scalar `:- c` globals (name + is-float).
            bw.Write((uint)nb.ScalarGlobals.Count);
            foreach (var g in nb.ScalarGlobals)
            {
                WriteLengthPrefixedUtf8(bw, g.Name);
                bw.Write(g.IsFloat);
            }
        }
    }
}
