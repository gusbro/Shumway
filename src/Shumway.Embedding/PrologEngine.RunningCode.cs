using Shumway.Compiler.Ast;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>The clauses a version of a predicate in a buffer was compiled from,
/// before any transform, and the module they were compiled in.</summary>
internal sealed class VersionSource
{
    public readonly string Module;
    public readonly IReadOnlyList<Clause> Clauses;

    public VersionSource(string module, IReadOnlyList<Clause> clauses)
    {
        Module = module;
        Clauses = clauses;
    }
}

/// <summary>The clauses a dynamic predicate's snapshot was compiled from
/// (ADR-049, point 17), as they stood: its module's source clauses when the
/// module holds them, then the store's. The module's are taken from the
/// clauses the setup saw only when a load needs them.</summary>
internal sealed class SnapshotSource
{
    public readonly int Fid;
    public readonly string? StaticModule;
    public readonly Clause[]? ModuleClauses;
    public readonly IReadOnlyList<Clause> Store;
    public IReadOnlyList<Clause>? Static;

    public SnapshotSource(int fid, string? staticModule, Clause[]? moduleClauses, IReadOnlyList<Clause> store)
    {
        Fid = fid;
        StaticModule = staticModule;
        ModuleClauses = moduleClauses;
        Store = store;
    }
}

public sealed partial class PrologEngine
{
    // Held as long as the snapshot is: by its compiled code, or its copy.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<CompiledPredicate, SnapshotSource>
        _snapshotSources = new();

    private void NoteSnapshotSource(CompiledPredicate snap, int fid, bool fromModule, List<Clause> store)
    {
        string? module = null;
        Clause[]? clauses = null;
        if (fromModule)
            foreach (var (name, entry) in _moduleTransformCache)
                if (entry.HeadFids.Contains(fid))
                {
                    module = name;
                    clauses = entry.ClauseSnapshot;
                    break;
                }
        _snapshotSources.Add(snap, new SnapshotSource(fid, module, clauses, store));
    }

    /// <summary>The clauses <paramref name="snap"/> was compiled from, while
    /// something holds it.</summary>
    internal SnapshotSource? SnapshotSourceOf(CompiledPredicate snap)
        => _snapshotSources.TryGetValue(snap, out var source) ? source : null;

    private IReadOnlyList<Clause> StaticOf(SnapshotSource source)
        => source.Static ??= source is { StaticModule: { } module, ModuleClauses: { } clauses }
            ? SourceOfPredicate(new VersionSource(module, clauses), source.Fid)
            : Array.Empty<Clause>();

    /// <summary>Versions of predicates a load read to find the code its goal
    /// runs. For tests.</summary>
    internal long RunningCodeVersionsRead;

    /// <summary>ADR-015 (amendment of 2026-12-03): after a load in a goal changed
    /// what names mean in modules (<paramref name="changed"/>, the names by
    /// module), the code a frame of the goal can still run calls what the same
    /// clauses call compiled now: the goal's own body and every version of a
    /// predicate a word of the activation's control state points into, with the
    /// helpers they call. Each is compiled again in its module's present context
    /// and its call instructions are written over the old ones, in their own
    /// shape. Answers why it could not, for the first code whose calls do not
    /// align, or null.</summary>
    internal string? PatchRunningCode(Activation engine, Dictionary<string, HashSet<string>> changed)
    {
        if (engine.CurrentProgram is null
            || engine.CurrentFunctorAddresses is not LayeredIntMap<int> addrMap)
            return null;
        var patch = new RunningCodePatch(this, engine, addrMap, changed);
        if (engine.HostProgram is LinkedProgram { QueryClauses: { } query, QueryEnd: > 0 }
            && changed.ContainsKey(DefaultModuleName))
            patch.Query(query);
        patch.ReachedVersions();
        if (patch.Patched) engine.BumpProgramGeneration();
        return patch.Error;
    }

    /// <summary>The clauses each predicate of the static region was compiled
    /// from: its module's at the setup that built the region.</summary>
    private Func<int, VersionSource?> StaticRegionSources()
    {
        var byFid = new Dictionary<int, VersionSource>();
        foreach (var (module, entry) in _moduleTransformCache)
        {
            var source = new VersionSource(module, entry.ClauseSnapshot);
            foreach (int fid in entry.HeadFids) byFid[fid] = source;
        }
        return fid => byFid.TryGetValue(fid, out var s) ? s : null;
    }

    // ADR-049: the activation's hooks into the code a load retired, made once.
    private Func<Activation, int, int>? _retiredCallResolver;
    private Action<Activation>? _retiredCodeLeft;
    private Func<Activation, int, int, int>? _retiredBuildResolver;

    /// <summary>ADR-049 (point 13): an activation resumes compiled code a load
    /// retired; it continues on Tier-0 at the point of the bytecode the cursor
    /// stands for, in the version the code was compiled from, which the load
    /// patched (<see cref="PatchRunningCode"/>). Raises a system error when the
    /// cursor stands for no point the interpreter can enter: the old code would
    /// run what the program no longer is.</summary>
    private bool DeoptRetired(Activation engine, Tier1Artifact artifact, int cursor)
    {
        // A continuation's point, or a choice point's alternative on the
        // backtrack path, which the load did not reach (pushed after it).
        int at = TierZeroAddressOf(engine, artifact, cursor, out int ret);
        if (at < 0)
            throw new PrologRuntimeException("system_error",
                CannotContinue(artifact.FunctorId, "its compiled code cannot go on from where it stopped"));
        if (ret >= 0) engine.SetChoicePointContinuation(ret);
        engine.DeoptToAddress(at);
        return true;
    }

    /// <summary>ADR-049 (point 16): where the interpreter continues for
    /// <paramref name="address"/> of the wasm build of the functor a load
    /// dropped, or -1.</summary>
    private int RetiredBuildAddress(Activation engine, int fid, int address)
        => IlPromotion.LoadRetiredOf(fid) is { BuildBase: >= 0 } artifact
            ? TierZeroAddressOf(engine, artifact, address, out _) : -1;

    // The continuation of the call a choice point of a callee compiled inline
    // returns to, in the caller's bytecode, or -1.
    private int ReturnAddressOf(Activation engine, Tier1Artifact artifact,
        Shumway.Compiler.Il.IlResumePoint point)
        => artifact.Sources is { } sources && sources.TryGetValue(point.RetFid, out var caller)
            && VersionStartOf(engine, caller) is int start and >= 0
            ? start + point.RetPc : -1;

    /// <summary>ADR-049 (point 14): the choice points of compiled code a load
    /// retired continue on Tier-0 at their alternatives, in the bytecode the
    /// code was compiled from, which the load patched; the code's own resume of
    /// them no longer finds them. A marker of that code the walk leaves, a
    /// continuation or a builtin's redo, resumes through
    /// <see cref="DeoptRetired"/>. Answers why a choice point or a frame of the
    /// goal is at a point the interpreter cannot enter, or null.</summary>
    internal string? RetargetRetiredChoicePoints(Activation engine)
    {
        string? error = null;
        engine.RetargetChoicePoints((_, bp, del, cursor) =>
        {
            Tier1Artifact? artifact;
            if (del is null)
            {
                (int fid, cursor) = Activation.DecodeResumeMarker(bp);
                artifact = IlPromotion.LoadRetiredOf(fid);
            }
            else artifact = IlPromotion.LoadRetiredOwning(del, cursor);
            if (artifact is null) return (-1, -1);
            // A wasm build's choice point names the instruction a choice
            // point of Tier-0 names (ADR-049, point 16).
            int at = -1, ret = -1;
            if (artifact.BuildBase >= 0) at = TierZeroAddressOf(engine, artifact, cursor, out ret);
            else if ((del is null ? artifact.TryGetPoint(cursor, out var point)
                         : artifact.TryGetPointOf(del, cursor, out point)) && point.Alt)
                at = TierZeroAddressOf(engine, artifact, point, out ret);
            if (at < 0)
            {
                // The code's own resume runs the old code: no deopt reaches it.
                if (del is not null)
                    error ??= CannotContinue(artifact.FunctorId,
                        "its compiled code cannot be backtracked into");
                return (-1, -1);
            }
            return (at, ret);
        });
        engine.ForEachResumeMarker((fid, cursor) =>
        {
            if (error is not null || cursor == 0 || IlPromotion.LoadRetiredOf(fid) is not { } artifact) return;
            if (TierZeroAddressOf(engine, artifact, cursor, out _) >= 0) return;
            error = CannotContinue(fid, "its compiled code cannot go on from where it stopped");
        });
        // Code with no wake points that runs the load goes on in its old code
        // after the builtin (ADR-049, point 17).
        if (error is null && IlPromotion.RetiredRunningWithoutWakePoints(engine) is int running and not 0)
            error = CannotContinue(running, "its compiled code cannot go on from where it stopped");
        return error;
    }

    // The error of code that ran at a load and cannot go on after it: who, in
    // the program's terms (the engine's own names say nothing to its reader),
    // why, and what to do. The load itself is done.
    private static string CannotContinue(int fid, string why)
    {
        string who = "a clause added as the program ran";
        if (fid >= 0)
        {
            int bare = ModuleQualify.TryDemangle(fid, out _, out int b) ? b : fid;
            var (atomId, arity) = FunctorTable.Lookup(bare);
            string name = AtomTable.GetById(atomId)?.Name ?? "?";
            who = name == "__query__" || GeneratedNames.IsOfQuery(name) ? "this goal"
                : GeneratedNames.Is(name) ? "a clause of the program"
                : name + "/" + arity;
        }
        return $"{who} cannot continue after the load: {why}; run the goal again";
    }

    // Where the interpreter continues for the cursor of artifact's code, a
    // wasm build's address or a compiled point, or -1; ret as below.
    private int TierZeroAddressOf(Activation engine, Tier1Artifact artifact, int cursor, out int ret)
    {
        ret = -1;
        if (artifact.BuildBase < 0)
            return artifact.TryGetPoint(cursor, out var point) ? TierZeroAddressOf(engine, artifact, point, out ret) : -1;
        if (artifact.Sources is not { } sources || !sources.TryGetValue(artifact.FunctorId, out var source))
            return -1;
        int start = VersionStartOf(engine, source), pc = cursor - artifact.BuildBase;
        return start >= 0 && pc >= 0 && pc < source.Bytecode.Length ? start + pc : -1;
    }

    // Where the interpreter continues for point of artifact's code, or -1;
    // ret, the continuation an inlined callee's alternative returns to, or -1.
    private int TierZeroAddressOf(Activation engine, Tier1Artifact artifact,
        Shumway.Compiler.Il.IlResumePoint point, out int ret)
    {
        ret = -1;
        if (!point.Plain || artifact.Sources is not { } sources
            || !sources.TryGetValue(point.CodeFid, out var source))
            return -1;
        int start = VersionStartOf(engine, source);
        if (start < 0) return -1;
        if (point.RetPc >= 0 && (ret = ReturnAddressOf(engine, artifact, point)) < 0) return -1;
        return start + point.Pc;
    }

    /// <summary>ADR-049 (point 14): the wake test in front of a call of
    /// <paramref name="calleeFid"/> in compiled code a load retired, which ran
    /// the load: where in the bytecode the code was compiled from, which the
    /// load patched, the call is made as the program makes it now. The call
    /// itself when CP holds its continuation; for a last call, the execute of
    /// any site of the code that made it, as the load patched them alike. -1
    /// when the load did not change the call.</summary>
    private int RetiredCallResume(Activation engine, int calleeFid)
    {
        if (IlPromotion.ArtifactOfCode(engine.RetiredArtifact) is not
                { RetiredByLoad: true, Sources: { } sources } artifact
            || engine.HostChainTable is not DynChainTable { PatchedCalls: { } patched })
            return -1;
        int cp = engine.Cp;
        if (Activation.IsResumeMarker(cp))
        {
            var (fid, cursor) = Activation.DecodeResumeMarker(cp);
            if (fid == artifact.FunctorId && artifact.TryGetPoint(cursor, out var point) && point.Plain && !point.Alt
                && sources.TryGetValue(point.CodeFid, out var src) && VersionStartOf(engine, src) is int start and >= 0)
            {
                int callAt = start + point.Pc - OpcodeTable.Get(Opcode.Call).Size;
                foreach (var (at, last, oldFid) in patched)
                    if (at == callAt && !last && oldFid == calleeFid) return at;
            }
        }
        var ranges = new List<(int Start, int End)>(sources.Count);
        foreach (var src in sources.Values)
            if (VersionStartOf(engine, src) is int start and >= 0) ranges.Add((start, start + src.Bytecode.Length));
        byte[] prog = engine.CurrentProgram!;
        int found = -1;
        foreach (var (at, last, oldFid) in patched)
        {
            if (!last || oldFid != calleeFid) continue;
            bool ours = false;
            foreach (var (s, e) in ranges)
                if (at >= s && at < e) { ours = true; break; }
            if (!ours) continue;
            if (found < 0) found = at;
            else if (prog[at] != prog[found] || BytecodeIO.ReadInt32(prog, at + 1) != BytecodeIO.ReadInt32(prog, found + 1))
                return -1;
        }
        return found;
    }

    // Where the bytecode of fid that the compiled code codeId read is laid in
    // engine's buffer, or -1.
    private int ArtifactCodeStart(Activation engine, int codeId, int fid)
    {
        // A bundle's code a load retired has no bytecode the interpreter can
        // continue in (ADR-049, point 17).
        if (codeId < 0)
            return fid == -codeId && IlPromotion.LoadRetiredOf(fid) is { BuildBase: < 0, Codes.Length: 0 }
                ? throw new PrologRuntimeException("system_error",
                    CannotContinue(fid, "it runs precompiled code, which cannot change as it runs"))
                : -1;
        return IlPromotion.ArtifactOfCode(codeId) is { Sources: { } sources } && sources.TryGetValue(fid, out var pred)
            ? VersionStartOf(engine, pred) : -1;
    }

    // Where the version compiled as pred is laid in engine's buffer, or -1.
    private static int VersionStartOf(Activation engine, CompiledPredicate pred)
    {
        if (engine.HostChainTable is DynChainTable table)
        {
            if (table.SnapshotCopies is { } copies)
                foreach (var copy in copies)
                    if (copy.Holds(pred)) return copy.Start;
            if (table.Versions is { } versions)
                foreach (var v in versions.Values)
                    if (ReferenceEquals(v.Pred, pred)) return v.Start;
            if (table.Dropped is { } dropped)
                foreach (var d in dropped)
                    if (d.Version is { } v && ReferenceEquals(v.Pred, pred)) return v.Start;
        }
        if (engine.HostProgram is LinkedProgram { Map: { } map })
            foreach (var (addr, p) in map)
                if (ReferenceEquals(p, pred)) return addr;
        return -1;
    }

    /// <summary>Compiles <paramref name="clauses"/>, the source of one predicate
    /// of <paramref name="module"/> with nothing transformed, as a live link
    /// compiles them now.</summary>
    private IReadOnlyList<CompiledPredicate> CompileInPresentContext(
        IReadOnlyList<Clause> clauses, string module)
        => CompileRewritten(RewriteInPresentContext(clauses, module));

    /// <summary>Compiles the clauses <paramref name="source"/> holds for the
    /// snapshot of dynamic predicate <paramref name="fid"/>, as the snapshot was
    /// compiled and in the context its clauses compile in now.</summary>
    private IReadOnlyList<CompiledPredicate> CompileSnapshotInPresentContext(int fid, SnapshotSource source)
    {
        var rewritten = source.StaticModule is { } module
            ? RewriteInPresentContext(StaticOf(source), module) : new List<Clause>();
        var ctx = AssertContextFor(fid);
        foreach (var c in TransformClauses(source.Store, ctx.ModuleName, EnableInlineIte))
            rewritten.Add(ModuleRewrite.Rewrite(c, ctx));
        // A snapshot has no dynamic layout.
        var dynamics = new HashSet<int>(_dynStore.Functors);
        dynamics.Remove(fid);
        return CompileRewritten(rewritten, dynamics);
    }

    private List<Clause> RewriteInPresentContext(IReadOnlyList<Clause> clauses, string module)
    {
        var manifest = _modules[module];
        var transformed = TransformClauses(clauses, module, EnableInlineIte);
        var locals = ComputeLocalFunctors(transformed, manifest.PublicFunctors);
        locals.UnionWith(CurrentLocalsOf(module));
        var ctx = NewRewriteContext(module, locals, manifest.Imports, manifest.OwnsDynamics,
            qualifiedResolver: true, scopesOperators: manifest.IsExportQualified);
        var rewritten = new List<Clause>(transformed.Count);
        foreach (var c in transformed) rewritten.Add(ModuleRewrite.Rewrite(c, ctx));
        return rewritten;
    }

    /// <summary>Compiles the goal's clauses, transformed at its setup, in user's
    /// context as a setup compiles them now.</summary>
    private IReadOnlyList<CompiledPredicate> CompileQueryInPresentContext(IReadOnlyList<Clause> transformed)
    {
        var locals = CurrentLocalsOf(DefaultModuleName);
        var ctx = _modules.TryGetValue(DefaultModuleName, out var user)
            ? new ModuleRewrite.Context(DefaultModuleName, locals, _dynStore.Functors, user.Imports)
            { QualifiedStaticResolver = ResolveQualifiedStatic, MetaArgSpec = MetaArgSpec }
            : new ModuleRewrite.Context(DefaultModuleName, locals, _dynStore.Functors)
            { QualifiedStaticResolver = ResolveQualifiedStatic, MetaArgSpec = MetaArgSpec };
        var rewritten = new List<Clause>(transformed.Count);
        foreach (var c in transformed) rewritten.Add(ModuleRewrite.Rewrite(c, ctx));
        return CompileRewritten(rewritten);
    }

    private IReadOnlyList<CompiledPredicate> CompileRewritten(List<Clause> rewritten,
        ISet<int>? dynamics = null)
    {
        int failStubAddr = OpcodeTable.Get(Opcode.Call).Size + OpcodeTable.Get(Opcode.Halt).Size;
        return new ModuleCompiler
        {
            EmitDebugInfo = _flags.EmitDebugInfo,
            DebugCodegen = _flags.DebugCodegen,
            DebugFileId = _debugFileId,
            NonDebuggableFunctors = _nonDebuggableFunctors,
            ElideRedundantCuts = _flags.ElideRedundantCuts,
            ArityArithmeticOf = ArityArithmeticOf,
        }.Compile(rewritten, cache: null, _literalPools,
            dynamicFunctors: dynamics ?? _dynStore.Functors, failStubAddr: failStubAddr).Predicates;
    }

    /// <summary>The clauses of <paramref name="source"/> that define the
    /// predicate <paramref name="fid"/>, after the meta-wrapper unfold the link
    /// applied to all of them.</summary>
    private List<Clause> SourceOfPredicate(VersionSource source, int fid)
    {
        int bare = ModuleQualify.TryDemangle(fid, out _, out int b) ? b : fid;
        bool opaque = _nonDebuggableModules.Contains(source.Module);
        var unfolded = (_flags.DebugCodegen && !opaque) ? source.Clauses : MetaWrapperUnfold.Apply(source.Clauses);
        var own = new List<Clause>();
        foreach (var c in unfolded)
            if (c.Kind != ClauseKind.Directive && HeadFunctorIdOf(c) == bare) own.Add(c);
        return own;
    }

    /// <summary>Rebuilds a dynamic predicate's view in <paramref name="engine"/>'s
    /// buffer with its rules in their module's present context
    /// (<see cref="RebuildEngineFidChainView"/>), and makes the clause code of
    /// the old view, which a frame of the goal may run, call what the rebuilt
    /// one calls. Answers why it could not, or null.</summary>
    internal string? RebuildDynamicViewRunning(Activation engine, int fid,
        Dictionary<string, HashSet<string>>? changed)
    {
        var table = GetChainTable(engine);
        List<DynChainEntry>? before = null;
        int oldEntry = -1;
        if (changed is not null && table is not null && table.Chains.TryGetValue(fid, out var chain)
            && engine.CurrentFunctorAddresses is LayeredIntMap<int> map && map.TryGetValue(fid, out oldEntry))
            before = new List<DynChainEntry>(chain.Entries);
        RebuildEngineFidChainView(engine, fid);
        if (before is null || engine.CurrentFunctorAddresses is not LayeredIntMap<int> addrMap
            || GetChainTable(engine) is not { } now || !now.Chains.TryGetValue(fid, out var rebuilt))
            return null;
        var after = new Dictionary<Clause, DynChainEntry>(ReferenceEqualityComparer.Instance);
        foreach (var e in rebuilt.Entries) after[e.Clause] = e;
        var patch = new RunningCodePatch(this, engine, addrMap, changed!);
        patch.Chunks(before, after, DynamicContextModule(fid), oldEntry);
        if (patch.Patched) engine.BumpProgramGeneration();
        return patch.Error;
    }

    /// <summary>One pass of <see cref="PatchRunningCode"/> over an activation's
    /// buffer.</summary>
    private sealed class RunningCodePatch
    {
        private readonly PrologEngine E;
        private readonly Activation _engine;
        private readonly LayeredIntMap<int> _addrMap;
        private readonly Dictionary<string, HashSet<string>> _changed;
        private readonly HashSet<int> _done = new();
        private readonly Stack<(Code Old, Code New)> _work = new();
        private Dictionary<int, int>? _fidAt;

        public bool Patched;
        public string? Error;

        public RunningCodePatch(PrologEngine e, Activation engine, LayeredIntMap<int> addrMap,
            Dictionary<string, HashSet<string>> changed)
        {
            E = e;
            _engine = engine;
            _addrMap = addrMap;
            _changed = changed;
        }

        private DynChainTable? Table => _engine.HostChainTable as DynChainTable;
        private LinkedProgram? Host => _engine.HostProgram as LinkedProgram;
        private byte[] Prog => _engine.CurrentProgram!;

        /// <summary>A stretch of code: <see cref="Length"/> bytes of
        /// <see cref="Bytes"/> from <see cref="At"/>, which hold the buffer's
        /// addresses from <see cref="Origin"/> (0 for the buffer, the load offset
        /// of a compile linked away from it, whose own predicates
        /// <see cref="Link"/> lays out). <see cref="Fid"/> names it in an
        /// error. The first <see cref="Skip"/> bytes became a trampoline: their
        /// goals are read from <see cref="Pred"/>'s compile.</summary>
        private readonly record struct Code(byte[] Bytes, int At, int Length, int Origin,
            Linker.LinkResult? Link, int Fid, int Skip = 0, CompiledPredicate? Pred = null);

        /// <summary>The goal's own body and its helpers.</summary>
        public void Query(IReadOnlyList<Clause> transformed)
        {
            var host = Host!;
            int queryAddr = -1;
            CompiledPredicate? queryPred = null;
            if (host.Map is { } map)
                foreach (var (addr, pred) in map)
                    if (addr >= host.QueryStart && addr < host.QueryEnd && IsQueryFunctor(pred.FunctorId))
                    {
                        queryAddr = addr;
                        queryPred = pred;
                        break;
                    }
            if (queryPred is null || !_done.Add(queryAddr)) return;
            var old = new Code(Prog, queryAddr, queryPred.Bytecode.Length, 0, null, queryPred.FunctorId);
            if (!Stale(old, _changed[DefaultModuleName])) return;
            AlignCompile(old, E.CompileQueryInPresentContext(transformed), _addrMap);
        }

        /// <summary>The versions of predicates in the buffer, the current ones and
        /// those a load replaced, that a word of the activation's control state
        /// points into: the code a frame or a choice point of it runs.</summary>
        public void ReachedVersions()
        {
            if (Table is not { } table) return;
            // And the code compiled code may resume into was compiled from: a
            // resume of it continues there (ADR-049, point 13).
            var sources = E.IlPromotion.ReachedSources();
            Versions(table, sources);
            Snapshots(table, sources);
        }

        // Read from the words of the goal's control state, each looked up by
        // its address: the versions of the buffer are not read, which made a
        // load cost the size of the program.
        private void Versions(DynChainTable table, HashSet<CompiledPredicate>? sources)
        {
            var current = table.VersionsByStart;
            List<LinkedVersion>? replaced = null;
            if (table.Dropped is { } dropped)
                foreach (var d in dropped)
                    if (d.Version is { } v) (replaced ??= new List<LinkedVersion>()).Add(v);
            if (current is not { Count: > 0 } && replaced is null) return;
            replaced?.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            E.RunningCodeVersionsRead += replaced?.Count ?? 0;

            var reached = new List<LinkedVersion>();
            var starts = new HashSet<int>();
            var words = new List<int>();
            _engine.CollectCodeWords(words);
            foreach (int word in words)
            {
                if (current is not null && DynChainTable.Holding(current, word) is { } running
                    && starts.Add(running.Start))
                    reached.Add(running);
                if (replaced is not null && DynChainTable.Holding(replaced, word) is { } old
                    && starts.Add(old.Start))
                    reached.Add(old);
            }
            if (sources is not null)
            {
                foreach (var pred in sources)
                    if (table.Versions is { } versions && versions.TryGetValue(pred.FunctorId, out var v)
                        && ReferenceEquals(v.Pred, pred) && starts.Add(v.Start))
                        reached.Add(v);
                if (replaced is not null)
                    foreach (var v in replaced)
                        if (sources.Contains(v.Pred) && starts.Add(v.Start)) reached.Add(v);
            }
            E.RunningCodeVersionsRead += reached.Count;
            reached.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            for (int i = 0; i < reached.Count && Error is null; i++) Version(reached[i]);
        }

        // ADR-049 (point 17): a dynamic predicate's snapshot a frame or a choice
        // point of the goal runs, compiled or as a copy in the buffer, continues
        // in a copy the load patches; compiled code resumes there on Tier-0.
        private void Snapshots(DynChainTable table, HashSet<CompiledPredicate>? sources)
        {
            var reached = new List<CompiledPredicate>();
            if (table.SnapshotCopies is { Count: > 0 } copies)
            {
                var sorted = new List<SnapshotCopy>(copies);
                sorted.Sort(static (a, b) => a.Start.CompareTo(b.Start));
                var from = new int[sorted.Count];
                var to = new int[sorted.Count];
                var hit = new bool[sorted.Count];
                for (int i = 0; i < sorted.Count; i++)
                {
                    from[i] = sorted[i].Start;
                    to[i] = sorted[i].End;
                }
                _engine.MarkReachedCode(from, to, hit);
                for (int i = 0; i < sorted.Count; i++)
                {
                    if (!hit[i]) continue;
                    if (sorted[i].Snapshot.TryGetTarget(out var snap)) reached.Add(snap);
                    else if (_changed.ContainsKey(E.DynamicContextModule(sorted[i].Fid)))
                        Fail(sorted[i].Fid, "the clauses it was running are gone");
                }
            }
            if (sources is not null)
                foreach (var pred in sources)
                    if (pred.IsDynamicSnapshot && !reached.Contains(pred)) reached.Add(pred);
            foreach (var snap in reached)
            {
                if (Error is not null) return;
                Snapshot(table, snap);
            }
        }

        private void Snapshot(DynChainTable table, CompiledPredicate snap)
        {
            int fid = snap.FunctorId;
            HashSet<string>? names = null;
            Changed(E.DynamicContextModule(fid));
            E._snapshotSources.TryGetValue(snap, out var source);
            if (source?.StaticModule is { } module) Changed(module);
            if (names is null) return;
            if (source is null)
            {
                Fail(fid, "the clauses it was running are gone");
                return;
            }
            int at = -1;
            if (table.SnapshotCopies is { } copies)
                foreach (var copy in copies)
                    if (copy.Holds(snap)) { at = copy.Start; break; }
            if (at < 0)
            {
                // Compiled code alone runs it: laid only when it names a name
                // the load changed.
                var pending = new Stack<Term>();
                if (!Names(E.StaticOf(source), names, pending) && !Names(source.Store, names, pending)) return;
                var laid = E.BuildShadowSnapshot(_engine, fid, snap);
                if (laid.Snapshot is null)
                {
                    Fail(fid, "its clauses cannot be compiled again"
                        + (laid.Refusal is { } refusal ? " (" + refusal + ")" : ""));
                    return;
                }
                at = laid.Address;
            }
            if (!_done.Add(at)) return;
            var old = OldCode(at, snap);
            if (!Stale(old, names)) return;
            AlignCompile(old, E.CompileSnapshotInPresentContext(fid, source),
                new OutlivingSymbols(_engine, _addrMap));

            void Changed(string m)
            {
                if (_changed.TryGetValue(m, out var n)) (names ??= new HashSet<string>()).UnionWith(n);
            }
        }

        private static bool Names(IReadOnlyList<Clause> clauses, HashSet<string> names, Stack<Term> pending)
        {
            foreach (var c in clauses)
                if (c.Kind != ClauseKind.Fact && TermNames(c.Term, names, pending)) return true;
            return false;
        }

        private void Version(LinkedVersion v)
        {
            int fid = v.Pred.FunctorId;
            // A public predicate is named bare, whoever declares it.
            string module = v.Source?.Module ?? E.PublicOwner(fid) ?? ModuleOf(fid);
            if (!_changed.TryGetValue(module, out var names) || !_done.Add(v.Start)) return;
            var old = OldCode(v.Start, v.Pred);
            if (!Stale(old, names)) return;
            var source = v.Source;
            var own = Clauses(source, fid);
            if (own.Count == 0 && IsGenerated(fid) && Owner(fid) is { } owner)
            {
                // A helper: its owner's clauses compile it again, under its name.
                // One with clauses of its own is the program's, whatever its name.
                source = owner.Source;
                own = Clauses(source, owner.Pred.FunctorId);
            }
            if (own.Count == 0)
            {
                Fail(fid, "its source is not there to compile it again");
                return;
            }
            AlignCompile(old, E.CompileInPresentContext(own, source!.Module),
                new OutlivingSymbols(_engine, _addrMap));
        }

        private List<Clause> Clauses(VersionSource? source, int fid)
            => source is not null && E._modules.ContainsKey(source.Module)
                ? E.SourceOfPredicate(source, fid) : new List<Clause>();

        // The version of the predicate whose clauses a helper came from: a
        // version that calls it, or calls a helper that does.
        private LinkedVersion? Owner(int helperFid)
        {
            if (Table is not { } table) return null;
            var seen = new HashSet<int> { helperFid };
            int fid = helperFid;
            while (true)
            {
                LinkedVersion? caller = null;
                if (table.Versions is { } versions)
                    foreach (var v in versions.Values)
                        if (Calls(v.Pred, fid)) { caller = v; break; }
                if (caller is null && table.Dropped is { } dropped)
                    foreach (var d in dropped)
                        if (d.Version is { } v && Calls(v.Pred, fid)) { caller = v; break; }
                if (caller is null) return null;
                int callerFid = caller.Pred.FunctorId;
                if (!IsGenerated(callerFid)) return caller;
                if (!seen.Add(callerFid)) return null;
                fid = callerFid;
            }
        }

        private static bool Calls(CompiledPredicate pred, int fid)
        {
            if (pred.FunctorId == fid) return false;
            foreach (var site in pred.CallSites)
                if (site.CalleeFunctorId == fid) return true;
            return false;
        }

        /// <summary>The clauses of a dynamic predicate's old view, each against
        /// its clause in the rebuilt one.</summary>
        public void Chunks(List<DynChainEntry> before, Dictionary<Clause, DynChainEntry> after,
            string module, int oldEntry)
        {
            if (!_changed.TryGetValue(module, out var names)) return;
            var pending = new Stack<Term>();
            foreach (var o in before)
            {
                bool calls = o.Clause.Kind != ClauseKind.Fact && TermNames(o.Clause.Term, names, pending);
                if (!calls) continue;
                if (o.ChunkAddr < 0 || o.ChunkLength <= 0
                    || !after.TryGetValue(o.Clause, out var n) || n.ChunkAddr < 0 || n.ChunkLength <= 0)
                {
                    if (Reached(oldEntry, o)) Fail(-1, "its code is gone");
                    continue;
                }
                if (!_done.Add(o.ChunkAddr)) continue;
                Align(new Code(Prog, o.ChunkAddr, o.ChunkLength, 0, null, -1),
                    new Code(Prog, n.ChunkAddr, n.ChunkLength, 0, null, -1));
            }
        }

        // Whether a frame or a choice point of an activation on the buffer is in
        // the old view: its chunk, or anywhere past its entry when the chunk is
        // not known.
        private bool Reached(int oldEntry, DynChainEntry o)
        {
            int start = o.ChunkAddr >= 0 ? o.ChunkAddr : oldEntry;
            int end = o.ChunkAddr >= 0 && o.ChunkLength > 0 ? o.ChunkAddr + o.ChunkLength : Prog.Length;
            Span<int> starts = stackalloc int[] { start };
            Span<int> ends = stackalloc int[] { end };
            Span<bool> reached = stackalloc bool[1];
            _engine.MarkReachedCode(starts, ends, reached);
            return reached[0];
        }

        // Links the compile away from the buffer and aligns the predicate it
        // compiles again with the old code.
        private void AlignCompile(Code old, IReadOnlyList<CompiledPredicate> compiled,
            IReadOnlyDictionary<int, int> external)
        {
            int origin = _engine.ProgramLength;
            Linker.LinkResult link;
            try
            {
                link = new Linker().Link(compiled, origin, externalSymbols: external);
            }
            catch (InvalidOperationException ex)
            {
                Fail(old.Fid, "it cannot be compiled again (" + ex.Message + ")");
                return;
            }
            CompiledPredicate? main = null;
            foreach (var pred in compiled)
                if (pred.FunctorId == old.Fid) { main = pred; break; }
            if (main is null)
                foreach (var pred in compiled)
                    if (BareOf(pred.FunctorId) == BareOf(old.Fid)) { main = pred; break; }
            if (main is null || !link.Addresses.TryGetValue(main.FunctorId, out int mainAt))
            {
                Fail(old.Fid, "it cannot be compiled again");
                return;
            }
            Align(old, new Code(link.Bytecode, mainAt - origin, main.Bytecode.Length, origin, link, main.FunctorId));
        }

        private void Align(Code old, Code neu)
        {
            _work.Push((old, neu));
            while (_work.Count > 0)
            {
                var (o, n) = _work.Pop();
                if (!AlignOne(o, n)) return;
            }
        }

        private bool AlignOne(Code old, Code neu)
        {
            var olds = Goals(old);
            var news = Goals(neu);
            if (olds.Count != news.Count)
                return Fail(old.Fid, "it makes a different number of calls now");
            for (int i = 0; i < olds.Count; i++)
            {
                if (olds[i].Shape == 'A' || news[i].Shape == 'A')
                {
                    if (olds[i].Shape != news[i].Shape)
                        return Fail(old.Fid, "its code is laid out differently now");
                    continue;
                }
                var o = Callee(old, olds[i]);
                var n = Callee(neu, news[i]);
                if (!n.Builtin && n.Fid >= 0 && n.Fid != neu.Fid && IsGenerated(n.Fid)
                    && (n.Internal || (o.Address >= 0 && n.Address >= 0 && o.Address != n.Address)))
                {
                    // A helper: the old code calls its own helper of the same kind,
                    // whose code is aligned in turn.
                    if (o.Builtin || (o.Fid != n.Fid
                        && (HelperKind(o.Fid) is not { } kind || kind != HelperKind(n.Fid))))
                        return Fail(old.Fid, "its control constructs are compiled differently now");
                    if (!TryCodeAt(o.Address, out var oldHelper))
                        return Fail(old.Fid, "part of its code is gone");
                    Code newHelper;
                    if (neu.Link is { } link && link.PredicatesByAddress.TryGetValue(n.Address, out var linked))
                        newHelper = new Code(neu.Bytes, n.Address - neu.Origin, linked.Bytecode.Length,
                            neu.Origin, link, linked.FunctorId);
                    else if (!TryCodeAt(n.Address, out newHelper))
                        return Fail(old.Fid, "part of its new code is missing");
                    if (_done.Add(oldHelper.At)) _work.Push((oldHelper, newHelper));
                    continue;
                }
                // Under the trampoline: no frame returns into it, and a call
                // into it reaches the new version.
                if (olds[i].At < 0) continue;
                if (n.Internal && n.Fid == neu.Fid) continue;
                if (o.Builtin == n.Builtin && o.Fid == n.Fid) continue;
                // A goal written M:G and compiled before M was loaded calls
                // ':'/2, which resolves G in M as it runs: to what the new
                // code names, a predicate or a builtin. The call stays as it is.
                if (!o.Builtin && o.Fid >= 0 && BareOf(o.Fid) == QualifiedCallFid) continue;
                if (NameOf(o) != NameOf(n))
                    return Fail(old.Fid, "one of its goals calls a different predicate now");
                if (!Rewrite(Prog, olds[i], n, news[i].Shape, out bool last))
                    return Fail(old.Fid, "one of its goals changes between a builtin and a predicate");
                Patched = true;
                // 'd' is `deallocate; execute`: the call is the second instruction.
                int callAt = olds[i].Shape == 'd' ? olds[i].At + 1 : olds[i].At;
                if (Table is { } table)
                {
                    (table.PatchedCalls ??= new()).Add((callAt, last, o.Fid));
                    if (!n.Builtin && CallTarget.IsUnresolved(n.Operand))
                        (table.LiveConsultUnresolved ??= new List<(int, int)>()).Add((callAt + 1, n.Fid));
                }
            }
            return true;
        }

        // Writes what n calls into o's instruction, in o's shape: a call stays a
        // call, a last call a last call, and every continuation stays where it was.
        // A builtin made a predicate needs a frame for its continuation: where
        // the new code makes the call frameless and last, the old code proceeds
        // right after it, and the call becomes an execute.
        private static bool Rewrite(byte[] prog, Goal o, Target n, char newShape, out bool last)
        {
            last = o.Shape != 'c';
            switch (o.Shape)
            {
                case 'c' when !n.Builtin && newShape == 'e':
                {
                    int size = OpcodeTable.Get(Opcode.Call).Size;
                    if ((Opcode)prog[o.At] != Opcode.CallBuiltin || (Opcode)prog[o.At + size] != Opcode.Proceed)
                        return false;
                    prog[o.At] = (byte)Opcode.Execute;
                    BytecodeIO.WriteInt32(prog, o.At + 1, n.Operand);
                    for (int at = o.At + OpcodeTable.Get(Opcode.Execute).Size; at < o.At + size; at++)
                        prog[at] = (byte)Opcode.Nop;
                    last = true;
                    return true;
                }
                case 'c':
                    // [op][target:4][live permanents:4]: the count stays.
                    prog[o.At] = (byte)(n.Builtin ? Opcode.CallBuiltin : Opcode.Call);
                    BytecodeIO.WriteInt32(prog, o.At + 1, n.Operand);
                    return true;
                case 'e':
                    prog[o.At] = (byte)(n.Builtin ? Opcode.ExecuteBuiltin : Opcode.Execute);
                    BytecodeIO.WriteInt32(prog, o.At + 1, n.Operand);
                    return true;
                case 'd':
                    // Unfused: a resume of compiled code makes the call by
                    // the execute alone (RetiredCallResume).
                    prog[o.At] = (byte)Opcode.Deallocate;
                    prog[o.At + 1] = (byte)(n.Builtin ? Opcode.ExecuteBuiltin : Opcode.Execute);
                    BytecodeIO.WriteInt32(prog, o.At + 2, n.Operand);
                    return true;
                default:
                    if (n.Builtin) return false;
                    BytecodeIO.WriteInt32(prog, o.At + 1, n.Operand);
                    return true;
            }
        }

        // `execute <new>`: what the entry of a version a reload replaced became.
        private const int TrampolineBytes = 5;

        // The first instruction boundary of code at or past at: a link fuses
        // instructions, it never moves a boundary.
        private static int FirstBoundaryPast(byte[] code, int at)
        {
            int pc = 0;
            while (pc < at && pc < code.Length)
            {
                var op = (Opcode)code[pc];
                int size = op == Opcode.Meta ? 6 : OpcodeTable.Get(code[pc]).Size;
                if (size <= 0) return code.Length;
                pc += size;
            }
            return pc;
        }

        /// <summary>A goal of linked code: where its instruction is, its shape
        /// (a call, a last call, a deallocating last call, a debuggable last
        /// call), and its operand: a builtin's id, a functor (a call into
        /// compiled code), or an address or the undefined sentinel.</summary>
        private readonly record struct Goal(int At, char Shape, char Kind, int Operand);

        private static List<Goal> Goals(Code c)
        {
            var goals = new List<Goal>();
            if (c.Skip > 0 && c.Pred is { } pred) SkippedGoals(pred, c.Skip, goals);
            byte[] code = c.Bytes;
            int end = c.At + c.Length;
            for (int pc = c.At + c.Skip; pc < end;)
            {
                var op = (Opcode)code[pc];
                int size = op == Opcode.Meta ? 6 : OpcodeTable.Get(code[pc]).Size;
                if (size <= 0) break;
                switch (op)
                {
                    case Opcode.Call or Opcode.CallBytecode:
                        goals.Add(new Goal(pc, 'c', 'a', BytecodeIO.ReadInt32(code, pc + 1)));
                        break;
                    case Opcode.CallIl:
                        goals.Add(new Goal(pc, 'c', 'f', BytecodeIO.ReadInt32(code, pc + 1)));
                        break;
                    case Opcode.DebugLastCall:
                        goals.Add(new Goal(pc, 'l', 'a', BytecodeIO.ReadInt32(code, pc + 1)));
                        break;
                    case Opcode.Execute or Opcode.ExecuteBytecode:
                        goals.Add(new Goal(pc, 'e', 'a', BytecodeIO.ReadInt32(code, pc + 1)));
                        break;
                    case Opcode.ExecuteIl:
                        goals.Add(new Goal(pc, 'e', 'f', BytecodeIO.ReadInt32(code, pc + 1)));
                        break;
                    case Opcode.DeallocateExecute:
                        goals.Add(new Goal(pc, 'd', 'a', BytecodeIO.ReadInt32(code, pc + 1)));
                        break;
                    case Opcode.CallBuiltin:
                        goals.Add(new Goal(pc, 'c', 'b', BytecodeIO.ReadInt32(code, pc + 1)));
                        break;
                    case Opcode.Allocate or Opcode.AllocateGetLevel:
                        // Where frames begin, among the goals: the old code and
                        // the new must allocate between the same goals.
                        goals.Add(new Goal(pc, 'A', '\0', 0));
                        break;
                    case Opcode.ExecuteBuiltin:
                        goals.Add(new Goal(pc, 'e', 'b', BytecodeIO.ReadInt32(code, pc + 1)));
                        break;
                    case Opcode.Deallocate when pc + 1 < end:
                    {
                        // `deallocate; execute`: a deallocating last call.
                        var next = (Opcode)code[pc + 1];
                        char kind = next switch
                        {
                            Opcode.ExecuteBuiltin => 'b',
                            Opcode.Execute or Opcode.ExecuteBytecode => 'a',
                            Opcode.ExecuteIl => 'f',
                            _ => '\0',
                        };
                        if (kind == '\0') break;
                        goals.Add(new Goal(pc, 'd', kind, BytecodeIO.ReadInt32(code, pc + 2)));
                        pc += 6;
                        continue;
                    }
                }
                pc += size;
            }
            return goals;
        }

        // The goals of the first skip bytes of pred's compile, by the functors
        // its call sites name: at -1, as they are not in the buffer any more.
        private static void SkippedGoals(CompiledPredicate pred, int skip, List<Goal> goals)
        {
            byte[] code = pred.Bytecode;
            var callees = new Dictionary<int, int>(pred.CallSites.Count);
            foreach (var site in pred.CallSites) callees[site.OpcodeOffset] = site.CalleeFunctorId;
            int CalleeAt(int offset)
                => callees.TryGetValue(offset, out int f) ? f : callees.TryGetValue(offset + 1, out f) ? f : -1;
            for (int pc = 0; pc < skip;)
            {
                var op = (Opcode)code[pc];
                int size = op == Opcode.Meta ? 6 : OpcodeTable.Get(code[pc]).Size;
                if (size <= 0) break;
                switch (op)
                {
                    case Opcode.Call or Opcode.CallBytecode or Opcode.CallIl:
                        goals.Add(new Goal(-1, 'c', 'f', CalleeAt(pc)));
                        break;
                    case Opcode.DebugLastCall:
                        goals.Add(new Goal(-1, 'l', 'f', CalleeAt(pc)));
                        break;
                    case Opcode.Execute or Opcode.ExecuteBytecode or Opcode.ExecuteIl:
                        goals.Add(new Goal(-1, 'e', 'f', CalleeAt(pc)));
                        break;
                    case Opcode.DeallocateExecute:
                        goals.Add(new Goal(-1, 'd', 'f', CalleeAt(pc)));
                        break;
                    case Opcode.CallBuiltin:
                        goals.Add(new Goal(-1, 'c', 'b', BytecodeIO.ReadInt32(code, pc + 1)));
                        break;
                    case Opcode.Allocate or Opcode.AllocateGetLevel:
                        goals.Add(new Goal(-1, 'A', '\0', 0));
                        break;
                    case Opcode.ExecuteBuiltin:
                        goals.Add(new Goal(-1, 'e', 'b', BytecodeIO.ReadInt32(code, pc + 1)));
                        break;
                    case Opcode.Deallocate when pc + 1 < code.Length:
                    {
                        var next = (Opcode)code[pc + 1];
                        if (next is Opcode.ExecuteBuiltin)
                            goals.Add(new Goal(-1, 'd', 'b', BytecodeIO.ReadInt32(code, pc + 2)));
                        else if (next is Opcode.Execute or Opcode.ExecuteBytecode or Opcode.ExecuteIl)
                            goals.Add(new Goal(-1, 'd', 'f', CalleeAt(pc + 1)));
                        else break;
                        pc += 6;
                        continue;
                    }
                }
                pc += size;
            }
        }

        /// <summary>What a goal calls: a builtin's id, or a functor and the
        /// address its code is at (-1 when unknown, or undefined), and whether
        /// that code is the compile's own.</summary>
        private readonly record struct Target(bool Builtin, int Fid, int Address, bool Internal, int Operand);

        private static readonly int QualifiedCallFid =
            FunctorTable.Intern(AtomTable.Intern(":", permanent: true).Id, 2);

        private Target Callee(Code c, Goal g)
        {
            switch (g.Kind)
            {
                case 'b':
                    return new Target(true, g.Operand, -1, false, g.Operand);
                case 'f':
                {
                    int addr = _addrMap.TryGetValue(g.Operand, out int a) ? a : -1;
                    return new Target(false, g.Operand, addr, false,
                        addr >= 0 ? addr : CallTarget.ForUndefined(g.Operand));
                }
                default:
                    if (CallTarget.IsUnresolved(g.Operand))
                        return new Target(false, -1 - g.Operand, -1, false, g.Operand);
                    if (c.Link is { } link && link.PredicatesByAddress.TryGetValue(g.Operand, out var own))
                        return new Target(false, own.FunctorId, g.Operand, true, g.Operand);
                    return new Target(false, FidAt(g.Operand), g.Operand, false, g.Operand);
            }
        }

        // The functor whose code is at addr in the buffer, or -1.
        private int FidAt(int addr)
        {
            if (Host is { Map: { } map } && map.TryGetValue(addr, out var pred)) return pred.FunctorId;
            if (Table is { TrampolineFids: { } trampolines } && trampolines.TryGetValue(addr, out int t)) return t;
            if (_fidAt is null)
            {
                _fidAt = new Dictionary<int, int>();
                foreach (var (fid, at) in _addrMap)
                    if (at >= 0 && !_fidAt.ContainsKey(at)) _fidAt[at] = fid;
                if (Table is { Versions: { } versions })
                    foreach (var (fid, v) in versions) _fidAt.TryAdd(v.Start, fid);
            }
            return _fidAt.TryGetValue(addr, out int f) ? f : -1;
        }

        // The code of a predicate laid at addr in the buffer.
        private bool TryCodeAt(int addr, out Code code)
        {
            code = default;
            if (addr < 0) return false;
            CompiledPredicate? pred = null;
            // Whether the code of a version is at addr itself: the one linked
            // there, or one a load replaced that an activation may still run.
            bool here = false;
            if (Host is { Map: { } map } && map.TryGetValue(addr, out var p) && p.Bytecode.Length > 0)
                pred = p;
            if (Table is { } table)
            {
                if (table.Versions is { } versions)
                    foreach (var v in versions.Values)
                        if (v.Start == addr) { pred = v.Pred; here = true; break; }
                if (table.Dropped is { } dropped)
                    foreach (var d in dropped)
                        if (d.Version is { } v && v.Start == addr) { pred = v.Pred; here = true; break; }
                if (pred is null && table.HelperCopies is { } copies)
                    foreach (var (_, copy) in copies)
                        if (copy.Addr == addr) { pred = copy.Pred; here = true; break; }
            }
            if (pred is null) return false;
            if (!here && IsTrampoline(addr))
            {
                // The map names the version a trampoline leads to. The one that
                // was linked behind it is released, and its bytes may hold other
                // code by now: a call into it runs the version linked now.
                if (Table?.Versions is not { } live || !live.TryGetValue(pred.FunctorId, out var now)
                    || now.Start == addr)
                    return false;
                code = OldCode(now.Start, now.Pred);
                return true;
            }
            code = OldCode(addr, pred);
            return true;
        }

        private Code OldCode(int addr, CompiledPredicate pred)
            => new(Prog, addr, pred.Bytecode.Length, 0, null, pred.FunctorId,
                IsTrampoline(addr) ? FirstBoundaryPast(pred.Bytecode, TrampolineBytes) : 0, pred);

        // The name and arity a goal calls, with no module.
        private static string NameOf(Target t)
        {
            if (t.Builtin)
            {
                var entry = Shumway.Builtins.BuiltinsRegistry.GetById(t.Fid);
                return entry.Name + "/" + entry.Arity;
            }
            if (t.Fid < 0) return "?/?";
            var (atomId, arity) = FunctorTable.Lookup(BareOf(t.Fid));
            return (AtomTable.GetById(atomId)?.Name ?? "?") + "/" + arity;
        }

        // Whether code, or a helper it calls, calls a name of names.
        private bool Stale(Code code, HashSet<string> names)
        {
            var pending = new Stack<Code>();
            var seen = new HashSet<int> { code.At };
            pending.Push(code);
            while (pending.Count > 0)
            {
                var c = pending.Pop();
                foreach (var g in Goals(c))
                {
                    if (g.Shape == 'A') continue;
                    var t = Callee(c, g);
                    string name = NameOf(t);
                    if (names.Contains(name.Substring(0, name.LastIndexOf('/')))) return true;
                    if (!t.Builtin && t.Fid >= 0 && IsGenerated(t.Fid) && seen.Add(t.Address)
                        && TryCodeAt(t.Address, out var helper))
                        pending.Push(helper);
                }
            }
            return false;
        }

        // Whether term holds an atom or a compound named in names.
        private static bool TermNames(Term term, HashSet<string> names, Stack<Term> pending)
        {
            pending.Clear();
            pending.Push(term);
            while (pending.Count > 0)
            {
                Term t = pending.Pop();
                if (t is AtomTerm a ? names.Contains(a.Name)
                    : t is CompoundTerm ct && names.Contains(ct.Functor))
                    return true;
                if (t is CompoundTerm walk)
                    foreach (var arg in walk.Args) pending.Push(arg);
            }
            return false;
        }

        // Whether the entry at addr became `execute <new>`.
        private bool IsTrampoline(int addr)
            => Table is { StableEntries: { } stable } && stable.ContainsValue(addr);

        private bool Fail(int fid, string why)
        {
            if (Error is null)
            {
                Error = CannotContinue(fid, why);
            }
            return false;
        }

        private static int BareOf(int fid) => ModuleQualify.TryDemangle(fid, out _, out int bare) ? bare : fid;

        private static string CannotContinue(int fid, string why)
            => PrologEngine.CannotContinue(fid, why);

        private static string ModuleOf(int fid)
            => ModuleQualify.TryDemangle(fid, out int moduleAtom, out _)
               && AtomTable.GetById(moduleAtom)?.Name is { } m ? m : DefaultModuleName;

        private static bool IsQueryFunctor(int fid)
        {
            var (atomId, _) = FunctorTable.Lookup(fid);
            return AtomTable.GetById(atomId)?.Name == "__query__";
        }

        // Whether fid names a predicate the engine generated (ADR-059's
        // amendment). Not any name that starts with '$': a program names its own
        // predicates so ('$lgt_load_files').
        private static bool IsGenerated(int fid) => GeneratedNames.Is(fid);

        // The kind of a generated helper ('$shum_disj_12' is a 'disj', a query's
        // 'q_disj'), or null when fid names no helper.
        private static string? HelperKind(int fid)
        {
            var (atomId, arity) = FunctorTable.Lookup(fid);
            string? name = AtomTable.GetById(atomId)?.Name;
            return GeneratedNames.HelperKind(name) is { } kind
                ? (GeneratedNames.IsOfQuery(name) ? "q_" : "") + kind + "/" + arity : null;
        }
    }
}
