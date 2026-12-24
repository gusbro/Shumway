using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Compiler.Il;

/// <summary>
/// Emits a persisted .NET assembly (.dll bytes) holding the
/// IL for every IL-promotable predicate in a set of compiled modules.
/// Counterpart to the runtime
/// <see cref="IlPredicateCompiler"/> which targets
/// <c>DynamicMethod</c>; this one targets <c>MethodBuilder</c> via
/// <see cref="PersistedAssemblyBuilder"/> so the IL lives in a .dll
/// that engines can load with <c>Assembly.Load(bytes)</c>, skipping
/// the IL emission step at load time.
///
/// <para>Self-referential IL choice-points (used by multi-clause and
/// non-leaf single-clause predicates) point at a static
/// <c>PredicateDelegate[]</c> field in the emitted type rather than
/// the process-wide
/// <see cref="IlPredicateCompiler.IndexedDelegateHolder"/> table. At
/// load time the engine fills the array with delegates created from
/// each <c>MethodInfo</c>, giving each bundle a self-contained
/// indirection that doesn't collide with other bundles' keys.</para>
/// </summary>
public static class PersistedIlBuilder
{
    /// <summary>The fully qualified name of the type emitted into the
    /// assembly. Load-side code uses
    /// <see cref="Assembly.GetType(string)"/> to find it.</summary>
    public const string TypeName = "Shumway.Compiled.ShumwayCompiledPredicates";

    /// <summary>The name of the static <c>PredicateDelegate[]</c>
    /// field that holds the self-referential delegate slots. Load-side
    /// code accesses it via reflection to populate the entries from
    /// <c>MethodInfo.CreateDelegate</c>.</summary>
    public const string DelegatesFieldName = "_delegates";

    /// <summary>Per-method metadata embedded in the assembly so the
    /// load path can map each emitted method back to its functor /
    /// arity / promotion shape without parsing IL.</summary>
    public sealed class Entry
    {
        public required int FunctorId { get; init; }
        public required string FunctorName { get; init; }
        public required int Arity { get; init; }
        public required string MethodName { get; init; }
        public required int DelegateSlot { get; init; }

        /// <summary>True iff this predicate's WAM body may be dropped
        /// (--strip-wam): its IL is self-contained, or it is an indexed
        /// predicate whose dispatch graph (<see cref="IndexGraph"/>) is persisted
        /// (so the delegate no longer reads the WAM).</summary>
        public required bool Strippable { get; init; }

        /// <summary>For an indexed predicate, the serialised
        /// WAM-independent dispatch graph (<see cref="IndexGraphCodec"/>); null
        /// for self-contained shapes. Registered at LoadBundle so a stripped
        /// indexed predicate dispatches without its WAM body.</summary>
        public byte[]? IndexGraph { get; init; }

        /// <summary>For a region method, the non-root members'
        /// external-entry cursor table (name, arity, MemberEntry cursor); null
        /// otherwise. Flows into <see cref="IlPersistedEntry.RegionMembers"/> so
        /// LoadBundle can alias a stripped member to its region entry.</summary>
        public IReadOnlyList<(string Name, int Arity, int Cursor)>? RegionMembers { get; init; }

        /// <summary>ADR-061: the predicate's continuation methods in the
        /// assembly, or null.</summary>
        public IlPredicateCompiler.CpsLayout? Cps { get; init; }

        /// <summary>ADR-049: the method wakes where Tier-0 does; else the
        /// engine wakes at its returns.</summary>
        public bool Wakes { get; init; }

        /// <summary>ADR-061: the IL bytes of the predicate's methods (its
        /// delegate's, and those of its continuation methods).</summary>
        public int Cost { get; init; }

        /// <summary>ADR-061: the clauses a call tries in the predicate's
        /// bytecode (<see cref="IlPredicateCompiler.ClausesACallTries"/>).</summary>
        public int Tries { get; init; } = 1;

        /// <summary>ADR-023: for a dynamic predicate's snapshot, the clauses
        /// it was compiled from; zero for any other predicate.</summary>
        public int SnapshotClauses { get; init; }

        /// <summary>ADR-015, amendment of 2026-12-07: for a dynamic predicate's
        /// snapshot, pairs of the cursor of a choice point of its own and the
        /// place of the clause it tries; null for none.</summary>
        public int[]? SnapshotAlternatives { get; init; }

        /// <summary>ADR-049: the predicates whose bytecode the method enters
        /// at a wake, whose WAM a bundle keeps.</summary>
        public int[] BytecodeEntered { get; init; } = Array.Empty<int>();

        /// <summary>The predicate is in several methods; null for one. Their
        /// delegates take the slots after <see cref="DelegateSlot"/>.</summary>
        public IlPersistedParts? Parts { get; init; }
    }

    /// <summary>Builds an in-memory .dll holding IL for every
    /// predicate in <paramref name="predicates"/> that the runtime IL
    /// compiler can handle. Returns the .dll bytes, the per-method
    /// metadata callers need at load time, and the
    /// <see cref="IlPatchSite"/> table the LoadBundle path uses to
    /// rewrite each baked build-time atom/functor id constant into the
    /// equivalent runtime-process id (functor/atom ids drift
    /// across processes since they're ordinal in the global AtomTable
    /// /FunctorTable, and the link process accumulates interns that
    /// the run process doesn't).</summary>
    /// <param name="prunableFids">Stage 9b-3 (dead-region prune): functor ids of
    /// absorbed-only predicates — reached only as <c>br</c>-members of some live region
    /// method, never standalone. They are skipped here (no standalone IL method emitted),
    /// since their code is already baked into the region methods that absorb them. They
    /// remain in <paramref name="predicates"/> (the callee map) so those region methods
    /// can still absorb their bodies, and they keep their Tier-0 WAM as a safety fallback
    /// (a later step may strip it). Null = no prune.</param>
    /// <param name="emitOnly">When non-null,
    /// only these functor ids get standalone IL methods; everything else in
    /// <paramref name="predicates"/> serves purely as the callee map for
    /// resolution. This is how a multi-entry bundle compiles each entry's IL
    /// against the whole program (cross-module calls resolve) while emitting
    /// each predicate exactly once, in its own entry.</param>
    /// <param name="bytecodeShipped">The functors whose bytecode the bundle
    /// carries: a wake hands the activation only to those (ADR-049). Null for
    /// every predicate in <paramref name="predicates"/>.</param>
    /// <param name="compiledByWorker">The bundle keeps its predicates' bytecode:
    /// the engine runs it until a predicate is hot, and the loader's worker
    /// compiles its method then. Such a method is optimized at once.</param>
    /// <param name="builtinAssemblies">The assemblies whose builtins the IL calls
    /// directly: the engine's own, which load wherever the bundle does. Any other
    /// builtin travels by name. Null for none.</param>
    public static (byte[] DllBytes, IReadOnlyList<Entry> Entries,
        IReadOnlyList<IlPatchSite> Patches) Build(
        string assemblyName,
        IReadOnlyDictionary<int, CompiledPredicate> predicates,
        ISet<int>? prunableFids = null,
        Func<int, IlPredicateCompiler.LiteralPoolSet>? pools = null,
        ISet<int>? emitOnly = null,
        ISet<int>? bytecodeShipped = null,
        bool compiledByWorker = false,
        ISet<Assembly>? builtinAssemblies = null)
    {
#if NETFRAMEWORK
        // Framework's native persisted emit: AssemblyBuilder in Save mode —
        // the API PersistedAssemblyBuilder was designed to mirror. Same
        // TypeBuilder / IlEmit.BuildMethod / patch-sentinel machinery below;
        // only the assembly shell and the save differ (disk-only Save, so a
        // per-call temp dir round-trips the bytes).
        string tempDir = Path.Combine(Path.GetTempPath(),
            "shumway-psab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string dllFileName = assemblyName + ".dll";
        var psab = AppDomain.CurrentDomain.DefineDynamicAssembly(
            new AssemblyName(assemblyName), AssemblyBuilderAccess.Save, tempDir);
        var module = psab.DefineDynamicModule(assemblyName, dllFileName);
#else
        var psab = new PersistedAssemblyBuilder(
            new AssemblyName(assemblyName), typeof(object).Assembly);
        var module = psab.DefineDynamicModule(assemblyName);
#endif
        var typeBuilder = module.DefineType(
            TypeName,
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);

        // The static field's array size must be known at type definition
        // time, but the slot count depends on how many predicates we
        // actually emit. Pre-pass to filter the persistable set.
        var ic = new IlPredicateCompiler();
        var probeCalleeMap = predicates;
        var eligible = new List<(int FunctorId, CompiledPredicate Pred)>();
        foreach (var (functorId, pred) in predicates)
        {
            if (emitOnly is not null && !emitOnly.Contains(functorId)) continue;
            // Stage 9b-3: an absorbed-only predicate gets no standalone IL method — its
            // body lives in the region methods that absorb it (it stays in the callee
            // map so they still find it). It keeps its WAM as a Tier-0 fallback.
            if (prunableFids?.Contains(functorId) == true) continue;
            // The predicate's own literal pools: an opcode that reads one is
            // accepted only with it, as in the emit below.
            var prevPools = IlPredicateCompiler.BeginPools(pools?.Invoke(functorId) ?? default);
            bool persistable;
            try { persistable = CanPersist(pred, probeCalleeMap); }
            finally { IlPredicateCompiler.EndPools(prevPools); }
            if (persistable) eligible.Add((functorId, pred));
        }

        // Static field _delegates: PredicateDelegate[] populated at load
        // time. Each persisted method references it for self-CP push and
        // for chain-style cross-predicate IL CP targets. Empty bundles
        // still get the field so the load path's reflection lookup
        // doesn't have to special-case "no eligible predicates".
        var delegatesField = typeBuilder.DefineField(
            DelegatesFieldName,
            typeof(PredicateDelegate[]),
            FieldAttributes.Public | FieldAttributes.Static);

        // Diagnostic env-var for bisecting persisted-IL correctness
        // issues on real-world programs: SHUMWAY_PERSIST_RANGE="lo,hi"
        // restricts the persisted set to predicates whose ordinal in
        // the eligible list (sorted by functorId) is in [lo, hi).
        // Predicates outside the range are still EmitPersistedMethod-
        // skipped at link time, so they fall back to runtime
        // bytecode/IL at LoadBundle. Bisect by halving the range
        // until the smallest range that still produces a wrong
        // answer names the divergent predicate(s).
        int rangeLo = 0;
        int rangeHi = int.MaxValue;
        DiagReadPersistRange(ref rangeLo, ref rangeHi);
        // Stable ordering for bisection: sort eligible by functorId.
        eligible.Sort((a, b) => a.FunctorId.CompareTo(b.FunctorId));

        // Switch the predicate compiler into persist mode so
        // every atom-id / functor-id / resume-marker constant emit
        // routes through a sentinel + records the IlPatchSite. After
        // psab.Save() below we scan the resulting PE for each
        // sentinel to fill in AbsoluteByteOffset.
        var patches = ic.BeginPersistEmit(bytecodeShipped, compiledByWorker, builtinAssemblies);
        var entries = new List<Entry>();
        int slot = 0;
        int ordinal = 0;
        DiagDumpBuildFids();
        foreach (var (functorId, pred) in eligible)
        {
            int thisOrdinal = ordinal++;
            DiagDumpOrdinal(thisOrdinal, functorId, pred);
            if (thisOrdinal < rangeLo || thisOrdinal >= rangeHi)
                continue;
            string functorName = ResolveFunctorName(functorId);
            // Method name layout: P_{slot}_{functorId}_{sanitisedName}.
            // The load path's reflection enumeration order isn't
            // guaranteed by the runtime, so slot and functorId both
            // live in the name where they can be parsed unambiguously.
            string methodName = SanitiseMethodName($"P_{slot}_{functorId}_{functorName}");
            // ADR-049, point 10: set once the emission was refused for a wake
            // point in a guard with no bytecode. The predicate is emitted
            // again with no CP-free guard, as another method: the refused one
            // stays in the type under the first name.
            bool guardsFirst = false;
        emitAgain:
            if (guardsFirst) methodName += "_g";
            // Snapshot patch-list size before this predicate's
            // emit so we can roll back partially-recorded patches on a
            // mid-emit failure (otherwise the post-Save scan would look
            // for sentinels that never landed in any method body).
            int patchesBeforeThisPred = patches.Count;
            // The emit bakes the predicate's floats and packed text from its
            // own pools, and puts its images in the patch.
            var emitPrevPools = IlPredicateCompiler.BeginPools(pools?.Invoke(functorId) ?? default);
            IlPredicateCompiler.TakeBytecodeEntered();
            IlPredicateCompiler.TakePersistedIlBytes();
            IlPredicateCompiler.BeginSnapshotAlternatives(pred);
            IlPredicateCompiler.CpsLayout? cps = null;
            try
            {
                using var first = guardsFirst ? new IlPredicateCompiler.GuardsFirstScope() : default;
                // ADR-061: the method and its continuation methods push the same
                // choice points, as at run time; a dynamic snapshot keeps its own.
                using var wam = IlPredicateCompiler.WamChoicePoints(
                    IlPredicateCompiler.CpsMode && !pred.IsDynamicSnapshot);
                // ADR-061: with continuation methods the predicate's delegate
                // is its cold method; a method of its own would be the same
                // code a fifth time. Not with no bytecode: the delegate then
                // compiles at its first call, on the engine's thread, and the
                // cold method is twice the code of a method of its own.
                void OwnMethod() => ic.EmitPersistedMethod(
                    typeBuilder, methodName, pred,
                    delegatesField: delegatesField,
                    slot: slot,
                    calleeMap: probeCalleeMap);
                if (!compiledByWorker) OwnMethod();
                if (!pred.IsDynamicSnapshot)
                    cps = ic.EmitPersistedCps(typeBuilder, pred, probeCalleeMap, slot);
                if (compiledByWorker && cps is not null)
                {
                    methodName = cps.ColdMethod;
                    ic.LastRegionMemberCursors = null;
                }
                else if (compiledByWorker) OwnMethod();
            }
            catch (Exception ex)
                when (ex is NotSupportedException or IlEmitException)
            {
                IlPredicateCompiler.EndPools(emitPrevPools);
                // What the failed emit collected is not the predicate's,
                // whether it is emitted again or skipped.
                IlPredicateCompiler.TakeSnapshotAlternatives();
                if (patches.Count > patchesBeforeThisPred)
                    patches.RemoveRange(patchesBeforeThisPred,
                        patches.Count - patchesBeforeThisPred);
                if (!guardsFirst && IlPredicateCompiler.RefusedForAGuardsWake(ex))
                {
                    guardsFirst = true;
                    goto emitAgain;
                }
                // CanPersist accepted this predicate but the emit failed (an
                // emitter check, or a construct the IL compiler does not
                // handle). The runtime promotion store skips such a predicate;
                // so does the build, rather than abort the whole .shum.
                System.Console.Error.WriteLine(ex is IlJitLimitsException
                    ? $"shumway-persisted-il: {functorName} stays bytecode: {ex.Message}"
                    : $"shumway-persisted-il: skipped {functorName} "
                        + $"(fid={functorId}): {ex.GetType().Name}: {ex.Message}");
                DiagDumpSkippedPredicate(functorName, functorId, pred, ex);
                continue;
            }
            // Persist the dispatch graph for an indexed predicate so its WAM can
            // be stripped (the delegate reads the registered graph, not the WAM).
            // In parts the head decides the index, over a graph of its own.
            var parts = ic.LastPersistedParts;
            byte[]? indexGraph = parts is not null ? null
                : IlPredicateCompiler.BuildPersistableIndexGraph(pred, probeCalleeMap);
            bool indexed = parts is null
                && IlPredicateCompiler.UsesWamBackedIndexedDispatch(pred, probeCalleeMap);
            int ownSlot = slot;
            slot += 1 + (parts?.Methods.Length ?? 0);
            entries.Add(new Entry
            {
                FunctorId = functorId,
                FunctorName = functorName,
                Arity = pred.Arity,
                MethodName = methodName,
                DelegateSlot = ownSlot,
                Parts = parts,
                IndexGraph = indexGraph,
                // A region method reports its members' external-entry
                // cursors so the load path can alias stripped members into it.
                RegionMembers = ic.LastRegionMemberCursors,
                // Strippable when self-contained (not indexed) or indexed with a
                // persisted graph. An indexed predicate whose graph build failed
                // keeps its WAM (the delegate would still read it).
                Strippable = !indexed || indexGraph is not null,
                Cps = cps,
                Wakes = IlPredicateCompiler.WakePoints,
                Cost = IlPredicateCompiler.TakePersistedIlBytes(),
                Tries = IlPredicateCompiler.ClausesACallTries(pred),
                SnapshotClauses = pred.IsDynamicSnapshot ? pred.ClauseCount : 0,
                SnapshotAlternatives = IlPredicateCompiler.TakeSnapshotAlternatives(),
                BytecodeEntered = IlPredicateCompiler.TakeBytecodeEntered(),
            });
            IlPredicateCompiler.EndPools(emitPrevPools);
        }

        typeBuilder.CreateType();
        ic.EndPersistEmit();

#if NETFRAMEWORK
        byte[] bytes;
        try
        {
            psab.Save(dllFileName);
            bytes = File.ReadAllBytes(Path.Combine(tempDir, dllFileName));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
        }
#else
        using var stream = new MemoryStream();
        psab.Save(stream);
        byte[] bytes = stream.ToArray();
#endif

        // Locate each sentinel in the saved PE and record
        // its absolute byte offset. Each sentinel is unique and is
        // emitted exactly once (via the 5-byte long form of ldc.i4),
        // so a single forward scan over the PE bytes finds them all.
        // We restrict the scan to method-body byte ranges so a stray
        // metadata int that happens to match a sentinel doesn't get
        // mistaken for a patch site.
        LocatePatchSites(bytes, patches);

        return (bytes, entries, patches);
    }

    /// <summary>Scans <paramref name="peBytes"/> within every method
    /// body's IL stream looking for each <see cref="IlPatchSite.Sentinel"/>;
    /// fills <see cref="IlPatchSite.AbsoluteByteOffset"/> with the byte
    /// position of the int operand (i.e. one byte past the
    /// <c>ldc.i4</c> opcode). Verifies every sentinel was found exactly
    /// once — duplicates indicate a metadata collision and the build
    /// fails loudly rather than silently emitting a bundle that will
    /// patch the wrong four bytes at LoadBundle time.</summary>
    private static void LocatePatchSites(byte[] peBytes, List<IlPatchSite> patches)
    {
        if (patches.Count == 0) return;
        var bySentinel = new Dictionary<int, IlPatchSite>(patches.Count);
        foreach (var s in patches)
        {
            if (!bySentinel.TryAdd(s.Sentinel, s))
                throw new InvalidOperationException(
                    $"Duplicate persisted-IL patch sentinel 0x{s.Sentinel:X8}.");
        }

        using var ms = new MemoryStream(peBytes, writable: false);
        using var peReader = new System.Reflection.PortableExecutable.PEReader(ms);
        var mdReader = peReader.GetMetadataReader();

        var siteMethod = new Dictionary<IlPatchSite, string>();
        foreach (var methodHandle in mdReader.MethodDefinitions)
        {
            var methodDef = mdReader.GetMethodDefinition(methodHandle);
            string methodName = mdReader.GetString(methodDef.Name);
            int rva = methodDef.RelativeVirtualAddress;
            if (rva == 0) continue; // abstract / external / no body
            int fileOffset = RvaToFileOffset(peReader.PEHeaders, rva);
            byte headerFirst = peBytes[fileOffset];
            int ilLength;
            int headerSize;
            switch (headerFirst & 0x03)
            {
                case 0x02: // tiny
                    headerSize = 1;
                    ilLength = headerFirst >> 2;
                    break;
                case 0x03: // fat
                    headerSize = 12;
                    // CodeSize @ offset 4 (uint32 LE).
                    ilLength = peBytes[fileOffset + 4]
                        | (peBytes[fileOffset + 5] << 8)
                        | (peBytes[fileOffset + 6] << 16)
                        | (peBytes[fileOffset + 7] << 24);
                    break;
                default:
                    continue;
            }
            int ilStart = fileOffset + headerSize;
            int ilEnd = ilStart + ilLength;
            // A proper opcode walk, not a sliding byte window.
            // The old heuristic ("any int preceded by byte 0x20") matched
            // sentinel-shaped bytes inside a `switch` instruction's jump
            // table: two adjacent 4-byte branch targets like 0x320 / 0x17E
            // lay out as … 20 03 00 00 7E … — indistinguishable from
            // `ldc.i4 0x7E000003` to the window. Surfaced by the Phase-33
            // bundle-wide calleeMap (more resolvable call sites → more resume
            // cursors → bigger cursor-switch tables). Walking real
            // instruction boundaries makes the exactly-once check sound.
            int q = ilStart;
            while (q < ilEnd)
            {
                byte b = peBytes[q];
                short opVal = b == 0xFE && q + 1 < ilEnd
                    ? (short)(0xFE00 | peBytes[q + 1]) : b;
                int opLen = b == 0xFE ? 2 : 1;
                if (!_ilOperandKind.TryGetValue(opVal, out var kind))
                    throw new InvalidOperationException(
                        $"Persisted-IL scan: unknown CIL opcode 0x{opVal:X4} at "
                        + $"0x{q:X8} in {methodName}.");
                int operandSize;
                switch (kind)
                {
                    case System.Reflection.Emit.OperandType.InlineNone:
                        operandSize = 0; break;
                    case System.Reflection.Emit.OperandType.ShortInlineVar:
                    case System.Reflection.Emit.OperandType.ShortInlineI:
                    case System.Reflection.Emit.OperandType.ShortInlineBrTarget:
                        operandSize = 1; break;
                    case System.Reflection.Emit.OperandType.InlineVar:
                        operandSize = 2; break;
                    case System.Reflection.Emit.OperandType.InlineI8:
                    case System.Reflection.Emit.OperandType.InlineR:
                        operandSize = 8; break;
                    case System.Reflection.Emit.OperandType.InlineSwitch:
                    {
                        int n = peBytes[q + opLen]
                            | (peBytes[q + opLen + 1] << 8)
                            | (peBytes[q + opLen + 2] << 16)
                            | (peBytes[q + opLen + 3] << 24);
                        operandSize = 4 + 4 * n;
                        break;
                    }
                    default:   // InlineI, tokens, br targets, ShortInlineR — 4 bytes
                        operandSize = 4; break;
                }
                if (opVal == 0x20 && q + opLen + 4 <= ilEnd)   // ldc.i4
                {
                    int p = q + opLen;
                    int v = peBytes[p]
                        | (peBytes[p + 1] << 8)
                        | (peBytes[p + 2] << 16)
                        | (peBytes[p + 3] << 24);
                    if (bySentinel.TryGetValue(v, out var site))
                    {
                        if (site.AbsoluteByteOffset != 0)
                            throw new InvalidOperationException(
                                $"Persisted-IL sentinel 0x{v:X8} found more than once "
                                + $"(first at 0x{site.AbsoluteByteOffset:X8} in "
                                + $"{siteMethod.GetValueOrDefault(site, "?")}, again at "
                                + $"0x{p:X8} in {methodName}); site kind={site.Kind} "
                                + $"name={site.Name}/{site.Arity}.");
                        site.AbsoluteByteOffset = p;
                        siteMethod[site] = methodName;
                    }
                }
                q += opLen + operandSize;
            }
        }

        foreach (var s in patches)
        {
            if (s.AbsoluteByteOffset == 0)
                throw new InvalidOperationException(
                    $"Persisted-IL sentinel 0x{s.Sentinel:X8} for "
                    + $"{s.Kind} {s.Name}/{s.Arity} was not located "
                    + $"in any method body: no IL was emitted for this site.");
        }
    }

    /// <summary>CIL opcode value → operand kind, built from
    /// <see cref="System.Reflection.Emit.OpCodes"/> via reflection (covers
    /// every one-byte and 0xFE-prefixed two-byte opcode). Drives the
    /// instruction walk in <see cref="LocatePatchSites"/>.</summary>
    private static readonly Dictionary<short, System.Reflection.Emit.OperandType>
        _ilOperandKind = BuildIlOperandTable();

    private static Dictionary<short, System.Reflection.Emit.OperandType> BuildIlOperandTable()
    {
        var map = new Dictionary<short, System.Reflection.Emit.OperandType>();
        foreach (var f in typeof(System.Reflection.Emit.OpCodes).GetFields(
            BindingFlags.Public | BindingFlags.Static))
        {
            if (f.GetValue(null) is System.Reflection.Emit.OpCode op)
                map[op.Value] = op.OperandType;
        }
        return map;
    }

    private static int RvaToFileOffset(
        System.Reflection.PortableExecutable.PEHeaders headers, int rva)
    {
        foreach (var section in headers.SectionHeaders)
        {
            if (rva >= section.VirtualAddress
                && rva < section.VirtualAddress + section.VirtualSize)
                return section.PointerToRawData + (rva - section.VirtualAddress);
        }
        throw new InvalidOperationException($"RVA 0x{rva:X8} is not in any section.");
    }

    /// <summary>Returns true iff <paramref name="pred"/> falls inside
    /// the IL compiler's promotable subset — exactly the set
    /// <see cref="IlPredicateCompiler.CanCompile"/> accepts. This
    /// covers single-clause-leaf, single-clause-with-meta-CP, indexed-
    /// atom dispatch, and try-me-else chains; the runtime path and
    /// the persisted path share the same eligibility check now.</summary>
    public static bool CanPersist(
        CompiledPredicate pred,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap = null)
    {
        // Indexed dispatch is persistable. Its IL bakes the
        // predicate's functor id via the patching mechanism (so a
        // fresh process resolves the runtime-process id at LoadBundle), and
        // the dispatch model is rebuilt lazily on first call from the
        // engine's linked code + switch tables. No build-time runtime state
        // crosses the process boundary.
        return new IlPredicateCompiler().CanCompile(pred, calleeMap);
    }

    // ----- Diag-build-only hooks (-p:ShumwayDiag=true), stripped
    // from normal builds via [Conditional("SHUMWAY_DIAG")]. -----

    /// <summary>SHUMWAY_PERSIST_RANGE="lo,hi" — bisection aid restricting the
    /// persisted set to eligible-ordinal range [lo, hi). No-op (defaults stay)
    /// in normal builds.</summary>
    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void DiagReadPersistRange(ref int rangeLo, ref int rangeHi)
    {
        var rangeStr = System.Environment.GetEnvironmentVariable("SHUMWAY_PERSIST_RANGE");
        if (string.IsNullOrEmpty(rangeStr)) return;
        var parts = rangeStr.Split(',');
        if (parts.Length == 2
            && int.TryParse(parts[0], out int rLo)
            && int.TryParse(parts[1], out int rHi))
        {
            rangeLo = rLo;
            rangeHi = rHi;
        }
    }

    /// <summary>SHUMWAY_PERSIST_DUMP_FIDS="name/arity,..." — prints each
    /// indicator's build-time atom/functor id (cross-process drift diagnosis;
    /// pair with the run side).</summary>
    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void DiagDumpBuildFids()
    {
        var dumpFidsEnv = System.Environment.GetEnvironmentVariable("SHUMWAY_PERSIST_DUMP_FIDS");
        if (string.IsNullOrEmpty(dumpFidsEnv)) return;
        foreach (var ind in dumpFidsEnv.Split(','))
        {
            var slash = ind.IndexOf('/');
            if (slash < 0) continue;
            // Substring rather than AsSpan: net48 has no span TryParse, and this
            // runs once per indicator at bundle-build time.
            if (!int.TryParse(ind.Substring(slash + 1), out int ar)) continue;
            string nm = ind.Substring(0, slash);
            int aid = AtomTable.Intern(nm).Id;
            int fid = FunctorTable.Intern(aid, ar);
            System.Console.Error.WriteLine($"[build-fid] {nm}/{ar} atom={aid} functor={fid}");
        }
    }

    /// <summary>SHUMWAY_PERSIST_DUMP_ORDINALS=1 — one line per eligible
    /// predicate with its bisection ordinal.</summary>
    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void DiagDumpOrdinal(int ordinal, int functorId, CompiledPredicate pred)
    {
        if (System.Environment.GetEnvironmentVariable("SHUMWAY_PERSIST_DUMP_ORDINALS") == "1")
            System.Console.Error.WriteLine(
                $"[persist] ord={ordinal} fid={functorId} {ResolveFunctorName(functorId)} clauses={pred.ClauseCount}");
    }

    /// <summary>SHUMWAY_PERSIST_SKIP_DUMP=&lt;file&gt; — appends the emit
    /// exception + bytecode of a predicate the persisted-IL build skipped.</summary>
    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private static void DiagDumpSkippedPredicate(
        string functorName, int functorId, CompiledPredicate pred, Exception ex)
    {
        var skipDumpPath = System.Environment.GetEnvironmentVariable("SHUMWAY_PERSIST_SKIP_DUMP");
        if (string.IsNullOrEmpty(skipDumpPath)) return;
        using var w = System.IO.File.AppendText(skipDumpPath);
        w.WriteLine($"=== {functorName} (fid={functorId}) ===");
        w.WriteLine(ex.ToString());
        if (ex is IlEmitException { Instructions.Length: > 0 } emitEx)
            w.WriteLine("---- IL so far ----\n" + emitEx.Instructions);
        w.WriteLine("---- Bytecode ----");
        int q = 0;
        while (q < pred.Bytecode.Length)
        {
            byte op = pred.Bytecode[q];
            var info = Shumway.Core.OpcodeTable.Get(op);
            w.Write($"  {q:D4}: {(Shumway.Core.Opcode)op,-22}");
            if (info.Size > 1)
            {
                for (int j = 1; j + 4 <= info.Size; j += 4)
                    w.Write($" {Shumway.Core.BytecodeIO.ReadInt32(pred.Bytecode, q + j)}");
            }
            w.WriteLine();
            if (info.Size == 0) break;
            q += info.Size;
        }
        w.WriteLine();
    }

    private static string ResolveFunctorName(int functorId)
    {
        var (atomId, arity) = FunctorTable.Lookup(functorId);
        string name = AtomTable.GetById(atomId)?.Name ?? "anon";
        return $"{name}/{arity}";
    }

    /// <summary>Maps a Prolog functor indicator (which can include
    /// operator characters, slashes, module-mangled <c>$</c> etc.) onto
    /// a CLR-identifier-safe method name. Reversibility doesn't matter
    /// here — the per-method <see cref="Entry"/> carries the original
    /// functor metadata so the load path doesn't need to parse names.</summary>
    private static string SanitiseMethodName(string raw)
    {
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (char c in raw)
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        return sb.ToString();
    }
}
