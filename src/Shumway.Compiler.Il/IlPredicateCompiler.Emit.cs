using System.Reflection;
using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Compiler.Il;

public sealed partial class IlPredicateCompiler
{
    /// <summary>Enable native-block inlining for subsequent compiles on this
    /// thread (see <see cref="_nativeInline"/>). Returns the previous context so
    /// the caller can restore it. Static — the context is thread-static, so it must
    /// be set on whichever thread actually runs the emit.</summary>
    public static Shumway.Compiler.NativeC.NativeInlineContext? BeginNativeInline(
        Shumway.Compiler.NativeC.NativeInlineContext? context)
    {
        var prev = _nativeInline;
        _nativeInline = context;
        return prev;
    }

    public static void EndNativeInline(Shumway.Compiler.NativeC.NativeInlineContext? restore)
        => _nativeInline = restore;

    /// <summary>The builtins whose calls the compiles on this thread make
    /// through <see cref="IlBuiltinGuard"/>, by id: those of code compiled
    /// for arity_compat. Null, every call is direct. Returns what was set
    /// before, for <see cref="EndBuiltinGuard"/>.</summary>
    public static Func<int, bool>? BeginBuiltinGuard(Func<int, bool>? guarded)
    {
        var prev = _builtinGuard;
        _builtinGuard = guarded;
        return prev;
    }

    public static void EndBuiltinGuard(Func<int, bool>? restore) => _builtinGuard = restore;

    [System.ThreadStaticAttribute]
    private static Func<int, bool>? _builtinGuard;

    private static readonly MethodInfo GuardedBuiltinCallMethod =
        typeof(IlBuiltinGuard).GetMethod(nameof(IlBuiltinGuard.Call))!;
    private static readonly MethodInfo GuardedBuiltinCallDirectMethod =
        typeof(IlBuiltinGuard).GetMethod(nameof(IlBuiltinGuard.CallDirect))!;

    /// <summary>The float-literal pool the predicate currently being compiled
    /// indexes (its own module's <c>FloatLiterals</c>), set by the driver before
    /// compiling. <c>get_float</c>/<c>put_float</c> resolve their <c>literalId</c>
    /// against this and bake the value as an <c>ldc.r8</c> constant — so the IL is
    /// process-independent (no patch needed for persisted bundles). When null,
    /// the float opcodes report as unsupported and the predicate stays Tier-0
    /// (safe fallback). Thread-static: set on whichever thread runs the emit.</summary>
    [System.ThreadStaticAttribute]
    private static System.Collections.Generic.IReadOnlyList<double>? _ilFloatPool;

    /// <summary>Set the float-literal pool for subsequent compiles on this thread
    /// (see <see cref="_ilFloatPool"/>). Returns the previous pool to restore.</summary>
    public static System.Collections.Generic.IReadOnlyList<double>? BeginFloatPool(
        System.Collections.Generic.IReadOnlyList<double>? pool)
    {
        var prev = _ilFloatPool;
        _ilFloatPool = pool;
        return prev;
    }

    public static void EndFloatPool(System.Collections.Generic.IReadOnlyList<double>? restore)
        => _ilFloatPool = restore;

    /// <summary>ADR-063: the image pool an emit reads: a persisted one puts
    /// each image of a <c>put_blit</c> in its patch site, a run-time one in
    /// the method's literal table, and follows an image's cells for the
    /// read-only form of a head stream. Null, predicates with images stay
    /// Tier-0.</summary>
    [System.ThreadStaticAttribute]
    private static System.Collections.Generic.IReadOnlyList<Shumway.Core.TermImage>? _ilImagePool;

    public static System.Collections.Generic.IReadOnlyList<Shumway.Core.TermImage>? BeginImagePool(
        System.Collections.Generic.IReadOnlyList<Shumway.Core.TermImage>? pool)
    {
        var prev = _ilImagePool;
        _ilImagePool = pool;
        return prev;
    }

    public static void EndImagePool(System.Collections.Generic.IReadOnlyList<Shumway.Core.TermImage>? restore)
        => _ilImagePool = restore;

    /// <summary>The packed-text pool a run-time emit reads: each <c>get_pstr</c> /
    /// <c>put_pstr</c> puts its text in the method's literal table. Null, a
    /// predicate with packed text stays Tier-0. A persisted emit bakes the
    /// bundle's id and needs none.</summary>
    [System.ThreadStaticAttribute]
    private static System.Collections.Generic.IReadOnlyList<Shumway.Core.TextLiteral>? _ilStringPool;

    public static System.Collections.Generic.IReadOnlyList<Shumway.Core.TextLiteral>? BeginStringPool(
        System.Collections.Generic.IReadOnlyList<Shumway.Core.TextLiteral>? pool)
    {
        var prev = _ilStringPool;
        _ilStringPool = pool;
        return prev;
    }

    public static void EndStringPool(System.Collections.Generic.IReadOnlyList<Shumway.Core.TextLiteral>? restore)
        => _ilStringPool = restore;

    /// <summary>The pools one compile reads, established together.</summary>
    public readonly record struct LiteralPoolSet(
        System.Collections.Generic.IReadOnlyList<double>? Floats,
        System.Collections.Generic.IReadOnlyList<Shumway.Core.TermImage>? Images,
        System.Collections.Generic.IReadOnlyList<Shumway.Core.TextLiteral>? Strings);

    /// <summary>Establishes <paramref name="pools"/> on this thread; returns
    /// the set to restore with <see cref="EndPools"/>.</summary>
    public static LiteralPoolSet BeginPools(LiteralPoolSet pools)
        => new(BeginFloatPool(pools.Floats), BeginImagePool(pools.Images), BeginStringPool(pools.Strings));

    public static void EndPools(LiteralPoolSet restore)
    {
        EndStringPool(restore.Strings);
        EndImagePool(restore.Images);
        EndFloatPool(restore.Floats);
    }

    /// <summary>True iff a <c>get_float</c>/<c>put_float</c> at <paramref name="pc"/>
    /// can be resolved against the current <see cref="_ilFloatPool"/> — the gate the
    /// opcode-support switches consult so the float opcodes are accepted only when
    /// the value can actually be baked.</summary>
    private static bool FloatLiteralResolvable(byte[] code, int pc)
    {
        if (_ilFloatPool is null) return false;
        int literalId = BytecodeIO.ReadInt32(code, pc + 1);
        return (uint)literalId < (uint)_ilFloatPool.Count;
    }

    /// <summary>ADR-022 item 2 — total native blocks inlined into IL across all
    /// compiles on this process (test/diagnostic observability: distinguishes a
    /// real inline from a fall-back to builtin dispatch, which is otherwise
    /// behaviourally identical).</summary>
    public static int NativeBlocksInlined;

    /// <summary>Begin a persisted-emit batch. Subsequent
    /// <see cref="EmitPersistedMethod"/> calls (until
    /// <see cref="EndPersistEmit"/>) accumulate patch sites into the
    /// returned list. <paramref name="bytecodeShipped"/>: the functors whose
    /// bytecode the bundle carries, the only ones a wake may hand the
    /// activation to (ADR-049); null for all. <paramref name="compiledByWorker"/>:
    /// the loader's worker compiles each method before it first runs, so it is
    /// optimized at once, like code emitted at run time.
    /// <paramref name="builtinAssemblies"/>: the assemblies whose builtins the IL
    /// calls directly, the engine's own, which load wherever a bundle does; any
    /// other builtin is named, and the loading process resolves it.</summary>
    public List<IlPatchSite> BeginPersistEmit(ISet<int>? bytecodeShipped = null, bool compiledByWorker = false,
        ISet<Assembly>? builtinAssemblies = null)
    {
        var list = new List<IlPatchSite>();
        _persistPatches = list;
        _persistNextSentinel = IlPatchSiteCodec.SentinelBase;
        _bytecodeEntered = new HashSet<int>();
        _bytecodeShipped = bytecodeShipped;
        _persistOptimized = compiledByWorker;
        _persistBuiltinAssemblies = builtinAssemblies;
        return list;
    }

    /// <summary>End the persisted-emit batch. Subsequent emits revert
    /// to direct-id mode (the runtime <c>DynamicMethod</c> path).</summary>
    public void EndPersistEmit()
    {
        _persistPatches = null;
        _bytecodeEntered = null;
        _bytecodeShipped = null;
        _persistOptimized = false;
        _persistedStubs = null;
        _persistBuiltinAssemblies = null;
    }

    private static void EmitAtomId(IlEmit emit, int atomId)
    {
        if (_persistPatches is null) { emit.LoadConstant(atomId); return; }
        string? name = Shumway.Core.AtomTable.GetById(atomId)?.Name;
        if (name is null)
            throw new InvalidOperationException(
                $"Persisted IL emit: atom id {atomId} has no name in the build-process AtomTable.");
        int sentinel = _persistNextSentinel++;
        _persistPatches.Add(new IlPatchSite
        {
            Sentinel = sentinel,
            Kind = IlPatchKind.Atom,
            Name = name,
            Arity = 0,
        });
        emit.LoadConstant(sentinel);
    }

    private static void EmitFunctorId(IlEmit emit, int functorId)
    {
        if (_persistPatches is null) { emit.LoadConstant(functorId); return; }
        var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(functorId);
        string? name = Shumway.Core.AtomTable.GetById(atomId)?.Name;
        if (name is null)
            throw new InvalidOperationException(
                $"Persisted IL emit: functor id {functorId} has no name in the build-process AtomTable.");
        int sentinel = _persistNextSentinel++;
        _persistPatches.Add(new IlPatchSite
        {
            Sentinel = sentinel,
            Kind = IlPatchKind.Functor,
            Name = name,
            Arity = arity,
        });
        emit.LoadConstant(sentinel);
    }

    /// <summary>The first marker of the run (<paramref name="functorId"/>,
    /// <paramref name="firstCursor"/> .. +<paramref name="count"/>-1), -1 when
    /// the run is not consecutive: <paramref name="runtimeBase"/>, reserved
    /// before the region emitted a marker, when the IL runs in this process; a
    /// patch the loader resolves otherwise. A constant either way, so the JIT
    /// folds the test of its sign.</summary>
    private static void EmitResumeMarkerRunBase(
        IlEmit emit, int functorId, int firstCursor, int count, int runtimeBase)
    {
        if (_persistPatches is null)
        {
            emit.LoadConstant(runtimeBase);
            return;
        }
        var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(functorId);
        string? name = Shumway.Core.AtomTable.GetById(atomId)?.Name;
        if (name is null)
            throw new InvalidOperationException(
                $"Persisted IL emit: resume marker functor id {functorId} has no name.");
        int sentinel = _persistNextSentinel++;
        _persistPatches.Add(new IlPatchSite
        {
            Sentinel = sentinel,
            Kind = IlPatchKind.ResumeMarkerRange,
            Name = name,
            Arity = arity,
            Cursor = firstCursor,
            Count = count,
        });
        emit.LoadConstant(sentinel);
    }

    private static void EmitResumeMarker(
        IlEmit emit, int functorId, int cursor)
    {
        if (_persistPatches is null)
        {
            // The linker's warm pass emits a scratch method nobody runs: it mints
            // no marker, or the loader could not reserve the region's run later.
            emit.LoadConstant(_persistScratch
                ? Shumway.Core.Activation.ResumeMarkerBase
                : Shumway.Core.Activation.EncodeResumeMarker(functorId, PartCursor(functorId, cursor)));
            return;
        }
        var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(functorId);
        string? name = Shumway.Core.AtomTable.GetById(atomId)?.Name;
        if (name is null)
            throw new InvalidOperationException(
                $"Persisted IL emit: resume marker functor id {functorId} has no name.");
        int sentinel = _persistNextSentinel++;
        _persistPatches.Add(new IlPatchSite
        {
            Sentinel = sentinel,
            Kind = IlPatchKind.ResumeMarker,
            Name = name,
            Arity = arity,
            Cursor = PartCursor(functorId, cursor),
        });
        emit.LoadConstant(sentinel);
    }

    // Packed text: the literal in the method's table at run time; persisted,
    // the text and its kind themselves, as a float is baked. Not the id: that
    // names the build engine's pool, and the loading engine's numbers its
    // literals in the order it met them.
    private static void EmitPstrLiteral(IlEmit emit, TextLiteral literal)
    {
        if (_persistPatches is null) { emit.LoadLiteral(literal); return; }
        emit.LoadConstant(literal.Text);
        emit.LoadConstant((int)literal.Kind);
    }

    // ADR-063, persisted only: the image goes in the patch, and the loader
    // bakes the id the process's image table gives it.
    private static void EmitImageId(IlEmit emit, int imageId)
    {
        if (_persistPatches is null) { emit.LoadConstant(imageId); return; }
        var pool = _ilImagePool
            ?? throw new InvalidOperationException("Persisted IL emit: put_blit without an image pool.");
        int sentinel = _persistNextSentinel++;
        _persistPatches.Add(new IlPatchSite
        {
            Sentinel = sentinel,
            Kind = IlPatchKind.Image,
            Name = "",
            Arity = 0,
            Image = pool[imageId],
        });
        emit.LoadConstant(sentinel);
    }

    /// <summary>The call to a builtin's implementation, its result on the stack:
    /// a direct call to the static method it is, when the method being emitted
    /// can reach it and, in a persisted bundle, it is one of the engine's own;
    /// the lookup of the entry and a call through its delegate otherwise (a
    /// lambda, a method out of reach, and in a bundle a host's builtin, which the
    /// loading process resolves by name).</summary>
    private static void EmitBuiltinImplCall(IlEmit emit, int builtinId)
    {
        EmitArtifactStore(emit, builtinId);
        bool guard = _builtinGuard is { } guarded && guarded(builtinId);
        var impl = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId).Impl;
        var method = impl.Method;
        if (impl.Target is null && method.IsStatic && impl.GetInvocationList().Length == 1
            && (_persistPatches is null
                ? emit.ReachesAnyMember || (method.IsPublic && method.DeclaringType!.IsVisible)
                : method.IsPublic && method.DeclaringType!.IsVisible
                    && _persistBuiltinAssemblies?.Contains(method.Module.Assembly) == true))
        {
            emit.LoadArgument(0);
            if (guard)
            {
                emit.LoadFunction(method);
                EmitHelperCall(emit, GuardedBuiltinCallDirectMethod);
            }
            else EmitHelperCall(emit, method);
            return;
        }
        if (guard)
        {
            emit.LoadArgument(0);
            EmitBuiltinId(emit, builtinId);
            EmitHelperCall(emit, GuardedBuiltinCallMethod);
            return;
        }
        EmitBuiltinId(emit, builtinId);
        EmitHelperCall(emit, BuiltinsRegistryGetByIdMethod);
        EmitHelperCall(emit, BuiltinEntryImplGetter);
        emit.LoadArgument(0);
        EmitHelperCall(emit, BuiltinImplInvokeMethod);
    }

    private static readonly FieldInfo CurrentBuiltinIdField =
        typeof(Activation).GetField(nameof(Activation._currentBuiltinId))!;

    /// <summary>The store a builtin call makes before it runs: the builtin an
    /// error it raises names (<see cref="Activation.CurrentBuiltinId"/>).</summary>
    /// <remarks>The id stored names the call's place too
    /// (<see cref="Activation.EncodeBuiltinSite"/>): a trace reads it, and the
    /// call pays nothing for it.</remarks>
    private static void EmitCurrentBuiltin(IlEmit emit, int builtinId, int pc)
    {
        emit.LoadArgument(0);
        if (!TryEmitBuiltinSite(emit, builtinId, pc)) EmitBuiltinId(emit, builtinId);
        emit.StoreField(CurrentBuiltinIdField);
    }

    /// <summary>Loads the site of the call of <paramref name="builtinId"/> at
    /// <paramref name="pc"/> of the code being emitted; false, and nothing
    /// loaded, when the code is no predicate's bytecode.</summary>
    private static bool TryEmitBuiltinSite(IlEmit emit, int builtinId, int pc)
    {
        var frames = SiteFrames(pc);
        if (frames is null) return false;
        if (_persistPatches is null) emit.LoadConstant(Activation.EncodeBuiltinSite(builtinId, frames));
        else
        {
            var entry = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId);
            var named = new (string, int, int)[frames.Count];
            for (int i = 0; i < named.Length; i++)
            {
                var (atomId, arity) = FunctorTable.Lookup(frames[i].CodeFid);
                named[i] = (AtomTable.GetById(atomId)?.Name ?? throw new InvalidOperationException(
                    $"Persisted IL emit: functor id {frames[i].CodeFid} has no name."), arity, frames[i].Pc);
            }
            int sentinel = _persistNextSentinel++;
            _persistPatches.Add(new IlPatchSite
            {
                Sentinel = sentinel,
                Kind = IlPatchKind.BuiltinSite,
                Name = entry.Name,
                Arity = entry.Arity,
                Frames = named,
            });
            emit.LoadConstant(sentinel);
        }
        return true;
    }

    private static readonly int IsBuiltinId = Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(
        FunctorTable.Intern(AtomTable.Intern("is", permanent: true).Id, 2), out int isId) ? isId : -1;

    /// <summary>The store of an arithmetic goal that leaves the inline lane,
    /// where it can raise: its error names is/2, and the place is this one.
    /// Never on the inline lane itself.</summary>
    private static void EmitArithSite(IlEmit emit, int pc)
    {
        if (IsBuiltinId >= 0) EmitCurrentBuiltin(emit, IsBuiltinId, pc);
    }

    // The place of the builtin call at pc of the code being emitted: its
    // predicate, then each predicate it is compiled into at a call that
    // returns to it, with the pc inside that call. Null when the code is no
    // predicate's bytecode.
    private static List<(int CodeFid, int Pc)>? SiteFrames(int pc)
    {
        if (CodeFid == 0) return null;
        var frames = new List<(int, int)>(2);
        bool waits = true;
        for (var f = _scope; f is not null; f = f.Outer)
        {
            var callee = f switch { LeafScope l => l.Callee, ChainScope c => c.Callee, _ => null };
            if (callee is null) continue;
            if (waits) frames.Add((callee.FunctorId, pc));
            // A shared copy is entered from several calls: which is not known here.
            if (f is ChainScope { Shared: not null })
            {
                frames.Add((CodeFid, -1));
                return frames;
            }
            pc = f.CallerPcAfter - 1;
            waits = f is not LeafScope { Tail: true };
        }
        if (waits) frames.Add((CodeFid, pc));
        return frames;
    }

    private static void EmitBuiltinId(IlEmit emit, int builtinId)
    {
        if (_persistPatches is null) { emit.LoadConstant(builtinId); return; }
        var entry = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId);
        int sentinel = _persistNextSentinel++;
        _persistPatches.Add(new IlPatchSite
        {
            Sentinel = sentinel,
            Kind = IlPatchKind.Builtin,
            Name = entry.Name,
            Arity = entry.Arity,
        });
        emit.LoadConstant(sentinel);
    }

    /// <summary>The IL of bytecode [start, end). In a continuation method with
    /// a resume point (ADR-061, CpsResumePoint), only the emission that holds
    /// the point runs, and from the point on.</summary>
    /// <summary>ADR-063: the <c>unify_blit</c> sites a region's emission gave
    /// their streams, for the compaction when the region measures past the
    /// cap (<see cref="IlRegionCost.CompactStreams"/>).</summary>
    [ThreadStatic] private static List<(byte[] Code, int Pc)>? _streamSites;

    private static void EmitClauseBody(
        IlEmit emit, byte[] code, int start, int end,
        IlLabel failLabel, IReadOnlyList<CallSite> callSites,
        Func<int>? callSiteIndexCounter = null,
        IlLabel[]? resumeLabels = null,
        SelfDelegateEmitter? emitSelfDelegate = null,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap = null,
        bool suppressProceedReturn = false,
        int cursorBase = 1,
        int selfFunctorId = -1,
        IlLabel? selfTailLabel = null,
        bool resetCursorBeforeSelfTail = false,
        IReadOnlyDictionary<int, InlineSite>? inlineSites = null,
        IReadOnlyDictionary<int, CompiledPredicate>? ruleInlineSites = null,
        RegionEmitContext? regionCtx = null,
        bool forceLeafRuleInline = false,
        string localSalt = "",
        GuardContEmitContext? guardContCtx = null,
        WakeEntry wakeEntry = WakeEntry.Dirty)
    {
        var rp = _cps?.Prune;
        if (rp is null || rp.State == CpsPruneState.Active)
        {
            EmitClauseBodyCore(emit, code, start, end, failLabel, callSites, callSiteIndexCounter, resumeLabels,
            emitSelfDelegate, calleeMap, suppressProceedReturn, cursorBase, selfFunctorId, selfTailLabel,
            resetCursorBeforeSelfTail, inlineSites, ruleInlineSites, regionCtx, forceLeafRuleInline,
            localSalt, guardContCtx, wakeEntry, resumeFrom: null);
            return;
        }
        if (rp.State == CpsPruneState.Done || !ReferenceEquals(code, rp.Code)
            || rp.PcAfter <= start || rp.PcAfter >= end)
            return;
        rp.State = CpsPruneState.Active;
        try
        {
            EmitClauseBodyCore(emit, code, start, end, failLabel, callSites, callSiteIndexCounter, resumeLabels,
            emitSelfDelegate, calleeMap, suppressProceedReturn, cursorBase, selfFunctorId, selfTailLabel,
            resetCursorBeforeSelfTail, inlineSites, ruleInlineSites, regionCtx, forceLeafRuleInline,
            localSalt, guardContCtx, wakeEntry, resumeFrom: rp);
        }
        finally { rp.State = CpsPruneState.Done; }
    }

    private static void EmitClauseBodyCore(
        IlEmit emit, byte[] code, int start, int end,
        IlLabel failLabel, IReadOnlyList<CallSite> callSites,
        Func<int>? callSiteIndexCounter,
        IlLabel[]? resumeLabels,
        SelfDelegateEmitter? emitSelfDelegate,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap,
        bool suppressProceedReturn,
        int cursorBase,
        int selfFunctorId,
        IlLabel? selfTailLabel,
        bool resetCursorBeforeSelfTail,
        IReadOnlyDictionary<int, InlineSite>? inlineSites,
        IReadOnlyDictionary<int, CompiledPredicate>? ruleInlineSites,
        RegionEmitContext? regionCtx,
        bool forceLeafRuleInline,
        string localSalt,
        GuardContEmitContext? guardContCtx,
        WakeEntry wakeEntry,
        CpsResumePoint? resumeFrom)
    {
        // In region mode every member is emitted into one shared IL method, so a
        // pc-based local name (unique within a single predicate, where pc starts at
        // 0) collides across members — two members each with, say, a put_variable at
        // pc 0 would both declare `freshRef_pc0`. Salt every per-member-emitted local
        // name with the member index so the shared method's local namespace stays
        // collision-free (the N-methods-vs-1-method merge is opaque to the engine —
        // this is the local-naming half of making that true).
        // localSalt (ADR-031): the explicit salt for regionCtx-null emissions that
        // still share a method with other bytecode — a tier-G guard slice inside a
        // region method, or an inlined callee body (whose callee-relative pcs
        // collide with the caller's own pc-named locals).
        string lt = regionCtx is null ? localSalt : $"_rm{regionCtx.CurrentMemberIndex}";
        _readUnit = null;   // ADR-063: no read-only unit spans an emission
        int pc = resumeFrom is null ? start
            : CpsEnterResumePoint(emit, resumeFrom, callSiteIndexCounter, resumeLabels);
        // What the wake queue holds here (a resume point knows nothing), and
        // the start of the instruction emitted last, whose effect on it the
        // next one reads.
        EnterWakeState(resumeFrom is null ? wakeEntry : WakeEntry.Dirty);
        int wakePrev = -1;
        // ADR-022 item 2 — the atom most recently put into argument register 0, or
        // -1. A `'$native_run'('$nb$…', regs)` goal loads its block-name atom into
        // A0 just before the call (see the disasm in NativeBundleTests); tracking it
        // lets the CallBuiltin handler recover which block to inline.
        int regZeroAtom = -1;
        // ADR-025 stage (b) — inline-ITE labels. `jump` targets (the end join)
        // get a label marked when the walk reaches the address; the else
        // resume label (a cursor-switch target) is marked at the trust_me.
        Dictionary<int, IlLabel>? jumpLabels = null;
        Dictionary<int, IlLabel>? iteElseLabels = null;
        // ADR-060: a window of instructions cannot span a pc a branch lands on.
        bool LabelAt(int p) => (jumpLabels?.ContainsKey(p) ?? false)
            || (iteElseLabels?.ContainsKey(p) ?? false);
        CloseResumeWindow();   // ADR-049: a body starts with no call behind it
        while (pc < end)
        {
            var op = (Opcode)code[pc];
            // The instruction before may have queued a wake: a binding, a
            // builtin, a callee's return. Its test sites read the state first.
            if (wakePrev >= 0 && !WakeNeutral(code, wakePrev, pc)) _wakeClean = false;
            wakePrev = pc;
            if (jumpLabels is not null && jumpLabels.Remove(pc, out var joinLabel))
            {
                // The end join is reachable from the then-branch's jump and by
                // falling through from the else branch; register state tracked
                // across the join is branch-dependent → reset.
                emit.MarkLabel(joinLabel);
                regZeroAtom = -1;
                _wakeClean = false;
                CloseResumeWindow();
            }
            AdvanceResumeWindow(op);   // ADR-049
            // Compiled code counts no inferences: only the interpreter does
            // (time/1, statistics(inferences, _)).
            CpsInstructionBoundary(emit, regionCtx is not null);   // ADR-061
            // Region compilation (Stage 3): a member block's proceed /
            // intra-region call become br's into the shared region method instead
            // of returning to the dispatch loop. Handled before the normal opcode
            // switch so the region layout takes precedence.
            if (regionCtx is not null) regionCtx.CalleeMap = calleeMap;
            if (regionCtx is not null
                && TryEmitRegionOpcode(emit, code, pc, op, regionCtx, ref pc))
                continue;
            if (op == Opcode.Meta)
            {
                // Dbg-info Meta opcode — runtime no-op. Skip
                // the 6 bytes (opcode + sub-byte + 4-byte payload) without
                // emitting any IL.
                pc += 6;
                continue;
            }
            if (_readUnit is not null)   // ADR-063: a stream under an image, in the read-only form
            {
                if (pc >= _readUnit.EndPc)
                {
                    _readUnit = null;
                }
                else
                {
                    if (!TryEmitReadOp(emit, code, pc, op, failLabel))
                        throw new InvalidOperationException(DescribeReadFailure(code, pc, op));
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }
            }
            if (op == Opcode.GetAtom)
            {
                int atomId = BytecodeIO.ReadInt32(code, pc + 1);
                int regIdx = BytecodeIO.ReadInt32(code, pc + 5);
                emit.LoadArgument(0);
                emit.LoadConstant(regIdx);
                EmitAtomId(emit, atomId);
                EmitHelperCall(emit, CellAtomMethod);
                EmitHelperCall(emit, EngineUnifyMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetInteger)
            {
                int value = BytecodeIO.ReadInt32(code, pc + 1);
                int regIdx = BytecodeIO.ReadInt32(code, pc + 5);
                emit.LoadArgument(0);
                emit.LoadConstant(regIdx);
                emit.LoadConstant((long)value);
                EmitHelperCall(emit, CellIntMethod);
                EmitHelperCall(emit, EngineUnifyMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetFloat)
            {
                // unify reg with Cell.Ref(MakeFloat(value)) — the value baked as
                // an ldc.r8 constant (resolved from the predicate's pool), so the
                // emitted IL is process-independent.
                int literalId = BytecodeIO.ReadInt32(code, pc + 1);
                int regIdx = BytecodeIO.ReadInt32(code, pc + 5);
                emit.LoadArgument(0);
                emit.LoadConstant(regIdx);
                emit.LoadArgument(0);
                emit.LoadConstant(_ilFloatPool![literalId]);
                EmitHelperCall(emit, EngineMakeFloatMethod);
                EmitHelperCall(emit, CellRefMethod);
                EmitHelperCall(emit, EngineUnifyMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetNil)
            {
                int regIdx = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                emit.LoadConstant(regIdx);
                emit.LoadConstant(AtomTable.EmptyListId);
                EmitHelperCall(emit, CellAtomMethod);
                EmitHelperCall(emit, EngineUnifyMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetValueX)
            {
                int srcReg = BytecodeIO.ReadInt32(code, pc + 1);
                int argReg = BytecodeIO.ReadInt32(code, pc + 5);
                if (InlineUnify && InlineUnifyTwoCells && InlineGetValueTwoCells && _cps is null && RegisterFileOf(emit) is { } gvxRf)
                {
                    // The two cells inline, as the wasm tier's EmitUnifyTwo.
                    System.Threading.Interlocked.Increment(ref InlineGetValueSites);
                    EmitUnifyTwoCells(emit, gvxRf,
                        () => EmitLoadRegisterConst(emit, srcReg),
                        () => EmitLoadRegisterConst(emit, argReg));
                    emit.BranchIfFalse(failLabel);
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }
                emit.LoadArgument(0);
                emit.LoadConstant(srcReg);
                emit.LoadConstant(argReg);
                EmitHelperCall(emit, EngineUnifyRegistersMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetVariableX)
            {
                // X[dest] := X[arg]
                int dest = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                EmitSetRegisterConst(emit, dest, () =>
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(arg);
                    EmitHelperCall(emit, EngineGetRegisterMethod);
                });
#if DEBUG
                if (DebugMode)
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(_emitOwnerFid);
                    emit.LoadConstant(dest);
                    emit.LoadConstant(arg);
                    emit.LoadConstant(pc);
                    EmitHelperCall(emit, DbgCheckGetVariableXMethod);
                }
#endif
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetVariableY)
            {
                // Y[slot] := X[arg]
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                EmitStoreY(emit, slot, () =>
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(arg);
                    EmitHelperCall(emit, EngineGetRegisterMethod);
                });
#if DEBUG
                if (DebugMode)
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(_emitOwnerFid);
                    emit.LoadConstant(slot);
                    emit.LoadConstant(arg);
                    emit.LoadConstant(pc);
                    EmitHelperCall(emit, DbgCheckGetVariableYMethod);
                }
#endif
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetValueY)
            {
                // unify(Y[slot], X[arg])
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                if (InlineUnify && InlineUnifyTwoCells && InlineGetValueTwoCells && _cps is null && RegisterFileOf(emit) is { } gvyRf)
                {
                    // The two cells inline, as the wasm tier's EmitUnifyTwo;
                    // the register-with-cell fast path below binds the
                    // register's variable only, and the clause compiler puts
                    // either side of a V = W of permanents in the register.
                    System.Threading.Interlocked.Increment(ref InlineGetValueSites);
                    EmitUnifyTwoCells(emit, gvyRf,
                        () => EmitLoadY(emit, slot),
                        () => EmitLoadRegisterConst(emit, arg));
                    emit.BranchIfFalse(failLabel);
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }
                emit.LoadArgument(0);
                emit.LoadConstant(arg);
                EmitLoadY(emit, slot);
                EmitHelperCall(emit, EngineUnifyMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutAtom)
            {
                int atomId = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                if (arg == 0) regZeroAtom = atomId;   // ADR-022 — track A0 for $native_run
                EmitSetRegisterConst(emit, arg, () =>
                {
                    EmitAtomId(emit, atomId);
                    EmitHelperCall(emit, CellAtomMethod);
                });
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutInteger)
            {
                int value = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                EmitSetRegisterConst(emit, arg, () =>
                {
                    emit.LoadConstant((long)value);
                    EmitHelperCall(emit, CellIntMethod);
                });
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutFloat)
            {
                // reg := Cell.Ref(MakeFloat(value)); value baked as ldc.r8.
                int literalId = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                EmitSetRegisterConst(emit, arg, () =>
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(_ilFloatPool![literalId]);
                    EmitHelperCall(emit, EngineMakeFloatMethod);
                    EmitHelperCall(emit, CellRefMethod);
                });
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutNil)
            {
                int arg = BytecodeIO.ReadInt32(code, pc + 1);
                EmitSetRegisterConst(emit, arg, () =>
                {
                    emit.LoadConstant(AtomTable.EmptyListId);
                    EmitHelperCall(emit, CellAtomMethod);
                });
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutValueX)
            {
                // X[arg] := X[src]
                int src = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                EmitSetRegisterConst(emit, arg, () => EmitLoadRegisterConst(emit, src));
#if DEBUG
                if (DebugMode)
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(_emitOwnerFid);
                    emit.LoadConstant(src);
                    emit.LoadConstant(arg);
                    emit.LoadConstant(pc);
                    EmitHelperCall(emit, DbgCheckPutValueXMethod);
                }
#endif
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutValueY
                && TryEmitSlotIdentity(emit, code, pc, end, callSites, failLabel, out int afterIdentity))
            {
                regZeroAtom = -1;
                pc = afterIdentity;
                continue;
            }
            if (op == Opcode.PutValueY)
            {
                // X[arg] := Y[slot]
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                EmitSetRegisterConst(emit, arg, () => EmitLoadY(emit, slot));
#if DEBUG
                if (DebugMode)
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(_emitOwnerFid);
                    emit.LoadConstant(slot);
                    emit.LoadConstant(arg);
                    emit.LoadConstant(pc);
                    EmitHelperCall(emit, DbgCheckPutValueYMethod);
                }
#endif
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutVariableX)
            {
                // X[arg] := X[dest] := Cell.Ref(engine.AllocateHeapUnbound())
                int dest = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                // Allocate fresh unbound, save its REF cell in a local, then
                // assign it to both X[dest] and X[arg].
                var refLocal = emit.DeclareLocal<Cell>($"freshRef_pc{pc}{lt}");
                emit.LoadArgument(0);
                EmitHelperCall(emit, EngineAllocateHeapUnboundMethod);
                EmitHelperCall(emit, CellRefMethod);
                emit.StoreLocal(refLocal);
                // X[dest] = local
                EmitSetRegisterConst(emit, dest, () => emit.LoadLocal(refLocal));
                // X[arg] = local
                EmitSetRegisterConst(emit, arg, () => emit.LoadLocal(refLocal));
#if DEBUG
                if (DebugMode)
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(_emitOwnerFid);
                    emit.LoadConstant(dest);
                    emit.LoadConstant(arg);
                    emit.LoadConstant(pc);
                    EmitHelperCall(emit, DbgCheckPutVariableXMethod);
                }
#endif
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutVariableY)
            {
                // Y[slot] := X[arg] := Cell.Ref(engine.AllocateHeapUnbound())
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                var refLocal = emit.DeclareLocal<Cell>($"freshRefY_pc{pc}{lt}");
                emit.LoadArgument(0);
                EmitHelperCall(emit, EngineAllocateHeapUnboundMethod);
                EmitHelperCall(emit, CellRefMethod);
                emit.StoreLocal(refLocal);
                EmitStoreY(emit, slot, () => emit.LoadLocal(refLocal));
                EmitSetRegisterConst(emit, arg, () => emit.LoadLocal(refLocal));
#if DEBUG
                if (DebugMode)
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(_emitOwnerFid);
                    emit.LoadConstant(slot);
                    emit.LoadConstant(arg);
                    emit.LoadConstant(pc);
                    EmitHelperCall(emit, DbgCheckPutVariableYMethod);
                }
#endif
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.Allocate)
            {
                int n = BytecodeIO.ReadInt32(code, pc + 1);
#if DEBUG
                if (DebugMode)
                {
                    var preELocal = emit.DeclareLocal<int>($"preE_alloc_pc{pc}{lt}");
                    emit.LoadArgument(0);
                    EmitHelperCall(emit, EngineEGetter);
                    emit.StoreLocal(preELocal);
                    emit.LoadArgument(0);
                    emit.LoadConstant(n);
                    EmitHelperCall(emit, EngineAllocateMethod);
                    emit.LoadArgument(0);
                    emit.LoadConstant(_emitOwnerFid);
                    emit.LoadConstant(n);
                    emit.LoadConstant(pc);
                    emit.LoadLocal(preELocal);
                    EmitHelperCall(emit, DbgCheckAllocateMethod);
                }
                else
#endif
                {
                    EmitAllocateOp(emit, n);
                }
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.Deallocate)
            {
#if DEBUG
                if (DebugMode)
                {
                    var preELocal = emit.DeclareLocal<int>($"preE_dealloc_pc{pc}{lt}");
                    emit.LoadArgument(0);
                    EmitHelperCall(emit, EngineEGetter);
                    emit.StoreLocal(preELocal);
                    emit.LoadArgument(0);
                    EmitHelperCall(emit, EngineDeallocateMethod);
                    emit.LoadArgument(0);
                    emit.LoadConstant(_emitOwnerFid);
                    emit.LoadLocal(preELocal);
                    emit.LoadConstant(pc);
                    EmitHelperCall(emit, DbgCheckDeallocateMethod);
                }
                else
#endif
                {
                    emit.LoadArgument(0);
                    EmitHelperCall(emit, EngineDeallocateMethod);
                }
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            // fused opcodes. Emit the equivalent pair of
            // engine calls; the size includes the padding Nop.
            if (op == Opcode.AllocateGetLevel)
            {
                int n = BytecodeIO.ReadInt32(code, pc + 1);
                int slot = BytecodeIO.ReadInt32(code, pc + 5);
                EmitAllocateOp(emit, n);
                emit.LoadArgument(0);
                emit.LoadConstant(slot);
                EmitHelperCall(emit, EngineGetLevelMethod);
                pc += OpcodeTable.Get(op).Size;   // 10
                continue;
            }
            if (op == Opcode.DeallocateProceed)
            {
                emit.LoadArgument(0);
                EmitHelperCall(emit, EngineDeallocateMethod);
                // Proceed semantics in IL: success return.
                if (!suppressProceedReturn)
                {
                    EmitCpsProceed(emit);   // ADR-061
                    emit.LoadConstant(true);
                    EmitReturn(emit);
                }
                pc += OpcodeTable.Get(op).Size;   // 2
                continue;
            }
            if (op == Opcode.Nop)
            {
                // Padding inside a fused opcode; the outer
                // fused-opcode case has already advanced PC past it, so
                // a standalone Nop in the walker is just a 1-byte skip.
                pc += 1;
                continue;
            }
            if (op == Opcode.TryMeElse)
            {
                // ADR-025 — the inline-ITE choice point (body-CP arity
                // sentinel; the eligibility filters guarantee no
                // dispatch-chain try_me_else reaches a body emit). The CP's
                // cursor is the else re-entry point, marked at TrustMe.
                int elseAddr = BytecodeIO.ReadInt32(code, pc + 1);
                int elseCursor;
                IlLabel elseResumeLabel;
                if (regionCtx is not null)
                {
                    // ITE in a region member: the plan gave this try_me_else
                    // pc a cursor (it rides the BuiltinResume site kind); the
                    // CP carries the region delegate + that cursor.
                    elseCursor = regionCtx.CursorBySite[
                        (regionCtx.CurrentMemberIndex, pc)];
                    elseResumeLabel = regionCtx.CursorLabels[elseCursor];
                }
                else
                {
                    if (callSiteIndexCounter is null || resumeLabels is null)
                        throw new InvalidOperationException(
                            "Inline ITE requires callSiteIndexCounter + resumeLabels "
                            + "for the ELSE resume cursor.");
                    int iteSiteIdx = callSiteIndexCounter();
                    elseCursor = cursorBase + iteSiteIdx - 1;
                    elseResumeLabel = resumeLabels[iteSiteIdx - 1];
                }
                (iteElseLabels ??= new())[elseAddr] = elseResumeLabel;
                // ADR-049 (point 14): Tier-0's else choice point names the trust_me.
                NoteResumePoint(_emitOwnerFid, elseCursor, elseAddr, alt: true);
                if (emitSelfDelegate is not null && WamCps)
                {
                    // ADR-061: the else choice point is a WAM one, as the
                    // predicate's other choice points.
                    int wamElse = elseCursor;
                    EmitPushIlChoicePoint(emit, emitSelfDelegate, e => e.LoadConstant(wamElse), 0, wamElse);
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }
                emit.LoadArgument(0);
                if (emitSelfDelegate is not null)
                {
                    // Direct re-entry (ADR-025 follow-up): the CP carries this
                    // predicate's own delegate + the else cursor — a failed
                    // condition re-enters the method straight at the cursor
                    // switch, the same contract as a clause-alt chain CP. The
                    // marker form below instead pays Resume → Pc=marker →
                    // dispatch loop → decode → delegate lookup → re-invoke per
                    // failed condition — measured +40% on boyer (a call-cond
                    // ITE per rewrite/2 entry) head-to-head without regions.
                    emitSelfDelegate(emit);
                    emit.LoadConstant(elseCursor);
                }
                else
                {
                    // Fallback: engine.PushIlChoicePoint(IlIteHelper.Resume,
                    // marker, 0) — resume via the dispatch loop.
                    emit.LoadField(IlIteHelperResumeField);
                    EmitResumeMarker(emit, _emitOwnerFid, elseCursor);
                }
                emit.LoadConstant(0);
                EmitHelperCall(emit, EnginePushIlCpMethod);
                if (emitSelfDelegate is not null)
                {
                    CpsRecordAlternative(elseCursor);
                    EmitCpsTagChoicePoint(emit);
                }
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.TrustMe)
            {
                // ADR-025 — the else entry. Reached only via the cursor switch
                // on backtrack (the CP pop already happened in TryBacktrack;
                // trust_me itself needs no IL); the first pass never falls
                // through — the preceding `jump` is unconditional.
                if (iteElseLabels is null || !iteElseLabels.Remove(pc, out var elseLabel))
                {
                    // ADR-061: a continuation method that starts inside the
                    // construct never reaches its else (the alternatives
                    // method does).
                    if (_cps?.Prune is not { State: CpsPruneState.Active })
                        throw new InvalidOperationException(
                            $"trust_me at pc={pc} has no pending inline-ITE else label.");
                    elseLabel = emit.DefineLabel($"ite_else_unreached_{NextLabelSeq()}");
                }
                emit.MarkLabel(elseLabel);
                regZeroAtom = -1;
                _wakeClean = false;
                pc += 1;
                continue;
            }
            if (op == Opcode.Jump)
            {
                // ADR-025 — unconditional intra-clause branch (the then-branch
                // end join). Forward-only by construction.
                int target = BytecodeIO.ReadInt32(code, pc + 1);
                jumpLabels ??= new Dictionary<int, IlLabel>();
                if (!jumpLabels.TryGetValue(target, out var endLabel))
                {
                    endLabel = emit.DefineLabel($"ite_end_{target}_{NextLabelSeq()}");
                    jumpLabels[target] = endLabel;
                }
                emit.Branch(endLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.NeckCut)
            {
                // Flush pending attribute wakeups before committing — a failed
                // constraint must backtrack while choice points still exist.
                if (!SkipWakeTest())
                {
                    EmitCutDrain(emit, failLabel, pc);
                    WakeTested();
                }
                emit.LoadArgument(0);
                EmitHelperCall(emit, EngineNeckCutMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetLevel)
            {
                // Y[slot] := RawInt(_b0) — capture the entry cut barrier.
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                emit.LoadConstant(slot);
                EmitHelperCall(emit, EngineGetLevelMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetLevelB)
            {
                // ADR-025 — Y[slot] := RawInt(B): the inline-ITE commit barrier.
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                emit.LoadConstant(slot);
                EmitHelperCall(emit, EngineGetLevelBMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.Cut)
            {
                // Deep cut: commit to the barrier stashed in Y[slot]. Flush
                // pending attribute wakeups first (see NeckCut above) so a
                // constraint that fails can still backtrack into the
                // about-to-be-pruned choice points.
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                if (!SkipWakeTest())
                {
                    EmitCutDrain(emit, failLabel, pc);
                    WakeTested();
                }
                emit.LoadArgument(0);
                emit.LoadConstant(slot);
                EmitHelperCall(emit, EngineCutToLevelMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.SoftCut)
            {
                // ADR-037 — inline ( Cond *-> Then ; Else ) commit. As with cut,
                // flush pending attribute wakeups first; then neutralise only the
                // else choice point named by Y[slot], leaving the condition's CPs.
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                if (!SkipWakeTest())
                {
                    EmitCutDrain(emit, failLabel, pc);
                    WakeTested();
                }
                emit.LoadArgument(0);
                emit.LoadConstant(slot);
                EmitHelperCall(emit, EngineSoftCutToLevelMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.CallBuiltin)
            {
                int builtinId = BytecodeIO.ReadInt32(code, pc + 1);
                // one GetById (was two: Name then Arity), and the
                // precomputed IsCall / IsDollarCall / IsBacktrackable flags
                // instead of per-walk name compares.
                var builtinEntry = Shumway.Builtins.BuiltinsRegistry.GetById(builtinId);
                int builtinArity = builtinEntry.Arity;
                if (IsWakeBuiltin(builtinEntry) && !SkipWakeTest())
                {
                    EmitWakePoint(emit, builtinArity, failLabel, pc);   // ADR-049
                    WakeTested();
                }

                // ADR-022 item 2 — inline an embedded native block directly into
                // this method's IL instead of dispatching `$native_run`. Declines
                // (falls through to the normal builtin dispatch, which runs the
                // block via the interpreter / runtime delegate) when no inline
                // context is set, the block can't be recovered, or it uses a
                // construct outside the compilable tier.
                if (_nativeInline is not null && builtinEntry.Name == "$native_run"
                    && NativeBlockInliner.TryEmit(emit, _nativeInline, regZeroAtom, failLabel,
                        e => { if (!TryEmitBuiltinSite(e, builtinId, pc)) e.LoadConstant(-1); }))
                {
                    if (_cps is { } nc) nc.NativeCode = true;   // ADR-061: see CompileCps
                    System.Threading.Interlocked.Increment(ref NativeBlocksInlined);
                    regZeroAtom = -1;
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }

                // ADR-024 fusion — emit fill_par/2 and reftype_term/2 inline (the
                // term ↔ slot marshalling) instead of dispatching them as builtins,
                // so the whole reftype flow is one IL sequence (no per-call dispatch).
                if (_nativeInline is not null && builtinArity == 2
                    && builtinEntry.Name == "fill_par"
                    && NativeBlockInliner.TryEmitFillPar(emit, _nativeInline))
                {
                    if (_cps is { } nc) nc.NativeCode = true;
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }
                if (_nativeInline is not null && builtinArity == 2
                    && builtinEntry.Name == "reftype_term"
                    && NativeBlockInliner.TryEmitReftypeTerm(emit, _nativeInline, failLabel))
                {
                    if (_cps is { } nc) nc.NativeCode = true;
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }

                if (builtinEntry.IsCall || builtinEntry.IsDollarCall)
                {
                    // meta-call dispatch. Three outcomes from
                    // IlMetaCallHelper.Dispatch:
                    //   target >= 0      → user predicate / control
                    //                      helper. Thread the dispatch
                    //                      exactly like a non-
                    //                      tail Call.
                    //   target == -2     → synchronous success (the goal
                    //                      was `!`, `true`, or a builtin
                    //                      that returned true). Fall
                    //                      through to the next opcode.
                    //   target == -1     → synchronous failure (the goal
                    //                      was `fail` or a builtin that
                    //                      returned false). Go to fail.
                    //
                    // Last-call optimisation: when the CallBuiltin is
                    // immediately followed by Proceed (or Deallocate +
                    // Proceed), the Tier-0 dispatcher leaves Cp alone so
                    // the called goal's proceed jumps straight back to
                    // the outer caller. The IL emit has to mirror this —
                    // setting Cp to a resume marker for the current IL
                    // would trap in an infinite loop (the bytecode
                    // interpreter would re-enter the IL at the resume
                    // cursor, immediately Proceed again, see Pc = Cp =
                    // same marker, and decode it again).
                    int nextOp = pc + OpcodeTable.Get(op).Size;
                    bool tailCall = nextOp < code.Length
                        && (Opcode)code[nextOp] == Opcode.Proceed
                        && !suppressProceedReturn;
                    // A last goal of a clause with a frame: the frame goes
                    // before the goal runs, and what only it held with it.
                    // A goal answered here (a builtin) goes on at the
                    // epilogue, which pops it.
                    bool framedTailCall = !tailCall && !suppressProceedReturn
                        && nextOp < code.Length
                        && ((Opcode)code[nextOp] == Opcode.DeallocateProceed
                            || (Opcode)code[nextOp] == Opcode.Deallocate
                               && nextOp + 1 < code.Length
                               && (Opcode)code[nextOp + 1] == Opcode.Proceed);
                    // inside a region the cursor comes from the
                    // plan (keyed by this site's pc) and the marker carries
                    // the REGION's fid, so the dispatch loop re-enters the
                    // region method at the right switch slot. Standalone
                    // keeps the sequential counter.
                    int resumeCursor;
                    IlLabel metaResumeLabel;
                    int markerOwnerFid;
                    if (regionCtx is not null)
                    {
                        resumeCursor = regionCtx.CursorBySite[
                            (regionCtx.CurrentMemberIndex, pc)];
                        metaResumeLabel = regionCtx.CursorLabels[resumeCursor];
                        markerOwnerFid = regionCtx.RegionFid;
                    }
                    else
                    {
                        if (callSiteIndexCounter is null || resumeLabels is null)
                            throw new InvalidOperationException(
                                "IL meta-call requires callSiteIndexCounter + "
                                + "resumeLabels for forward-resume cursor allocation.");
                        int siteIdx = callSiteIndexCounter();
                        resumeCursor = cursorBase + siteIdx - 1;
                        metaResumeLabel = resumeLabels[siteIdx - 1];
                        markerOwnerFid = _emitOwnerFid;
                    }

                    var target = emit.DeclareLocal<int>($"metaCallTarget_pc{pc}{lt}");

                    // A backtrackable builtin reached through this meta-call
                    // captures BuiltinReturnPc for its resume, exactly as one
                    // at a direct call_builtin site does. Without it the
                    // builtin keeps whatever the previous builtin call left
                    // there, and its first retry re-enters somewhere that was
                    // never its continuation. Tier-0's meta-call arm sets it
                    // for the same reason (BytecodeInterpreter, the IsCall
                    // branch); Tier-1 did not, so `call(append(_, _, L))` came
                    // back wrong the moment the caller was promoted.
                    //
                    // A tail site takes the CALLER's continuation instead: Cp
                    // is already the outer caller's there, and re-entering
                    // this method's own cursor after a tail call would loop.
                    emit.LoadArgument(0);
                    if (tailCall)
                    {
                        emit.LoadArgument(0);
                        EmitHelperCall(emit, EngineCpGetter);
                    }
                    else
                    {
                        EmitResumeMarker(emit, markerOwnerFid, resumeCursor);
                        CpsRecordContinuation(resumeCursor);   // ADR-061
                    }
                    EmitHelperCall(emit, EngineBuiltinReturnPcSetter);

                    // Compute the call arity and cut barrier per builtin.
                    //   call/N : arity = N, barrier = engine.B
                    //   $call/2: arity = 1, barrier = X[1].AsInt
                    emit.LoadArgument(0);                    // engine
                    if (builtinEntry.CarriesWhole)
                    {
                        emit.LoadConstant(builtinArity);
                        EmitHelperCall(emit, IlMetaCallHelperDispatchInMethod);
                    }
                    else if (builtinEntry.IsDollarCall)
                    {
                        emit.LoadConstant(1);                // arity 1
                        // barrier = ReadIntRegister(engine, 1) — derefs the
                        // X[1] cell once and extracts the int payload.
                        emit.LoadArgument(0);
                        emit.LoadConstant(1);
                        EmitHelperCall(emit, IlMetaCallHelperReadIntRegisterMethod);
                    }
                    else
                    {
                        emit.LoadConstant(builtinArity);
                        emit.LoadArgument(0);
                        EmitHelperCall(emit, EngineBGetter);
                    }
                    // convertBody: call/N converts (SS7.6.2); $call/2
                    // dispatches an already-converted body.
                    if (!builtinEntry.CarriesWhole)
                    {
                        emit.LoadConstant(!builtinEntry.IsDollarCall);
                        EmitHelperCall(emit, IlMetaCallHelperDispatchMethod);
                    }
                    emit.StoreLocal(target);

                    // target == -1 → fail
                    emit.LoadLocal(target);
                    emit.LoadConstant(IlMetaCallHelper.SyncFail);
                    emit.BranchIfEqual(failLabel);

                    // target == -2 → fall through (sync success)
                    var threadedLabel = emit.DefineLabel($"metaCallThread_pc{pc}_{NextLabelSeq()}");
                    emit.LoadLocal(target);
                    emit.LoadConstant(IlMetaCallHelper.SyncSuccess);
                    emit.UnsignedBranchIfNotEqual(threadedLabel);
                    // sync success — skip the threading and go to resume.
                    emit.Branch(metaResumeLabel);

                    emit.MarkLabel(threadedLabel);
                    // Threaded dispatch.
                    // Non-tail: SetCp(resume marker) so the bytecode
                    // interpreter re-enters this IL at resumeCursor
                    // after the callee proceeds.
                    // Tail: skip SetCp entirely. Cp stays as the outer
                    // caller's, and the callee's proceed jumps straight
                    // there — same last-call optimisation Tier-0 has
                    // for CallBuiltin followed by Proceed.
                    // Tail with a frame: the pop restores the outer
                    // caller's Cp.
                    if (framedTailCall)
                    {
                        emit.LoadArgument(0);
                        EmitHelperCall(emit, EngineDeallocateMethod);
                    }
                    else if (!tailCall)
                    {
                        emit.LoadArgument(0);
                        EmitResumeMarker(emit, markerOwnerFid, resumeCursor);
                        EmitHelperCall(emit, EngineSetCpMethod);
                    }
                    emit.LoadArgument(0);
                    emit.LoadLocal(target);
                    EmitHelperCall(emit, EngineSetPcMethod);
                    emit.LoadArgument(0);
                    emit.LoadConstant(true);
                    EmitHelperCall(emit, EngineIlTailCallPendingSetter);
                    emit.LoadConstant(true);
                    EmitReturn(emit);

                    emit.MarkLabel(metaResumeLabel);
                    NoteResumePoint(markerOwnerFid, resumeCursor, pc + OpcodeTable.Get(op).Size);   // ADR-049
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }

                // ADR-061: fail/0 is the fail branch, not a builtin dispatch. A
                // conditional branch on a constant: the emitter rejects the code after
                // an unconditional one as unreachable; the JIT folds it.
                if (CpsEmitting && builtinArity == 0 && builtinEntry.Name is "fail" or "false")
                {
                    emit.LoadConstant(1);
                    emit.BranchIfTrue(failLabel);
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }

                // ==/2 and \==/2 without the builtin dispatch, as the wasm tier
                // decides them in the module (EmitInlineCompare).
                if (builtinEntry.IsUnification && InlineUnify && InlineUnifyTwoCells
                    && _cps is null && RegisterFileOf(emit) is { } unifyRf)
                {
                    // =/2 over X0 and X1 inline, as the wasm tier's EmitInlineUnify.
                    // No error names it, so no current builtin is stored.
                    System.Threading.Interlocked.Increment(ref InlineUnifySites);
                    EmitUnifyTwoCells(emit, unifyRf,
                        () => EmitLoadRegisterConst(emit, 0),
                        () => EmitLoadRegisterConst(emit, 1));
                    emit.BranchIfFalse(failLabel);
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }

                if (builtinArity == 2 && builtinEntry.Name is "==" or "\\==")
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(0);
                    emit.LoadConstant(1);
                    EmitHelperCall(emit, EngineRegistersIdenticalMethod);
                    if (builtinEntry.Name == "==") emit.BranchIfFalse(failLabel);
                    else emit.BranchIfTrue(failLabel);
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }

                // Regular builtin (non-meta) — invoke entry.Impl directly.
                // entry = BuiltinsRegistry.GetById(id)
                // if (!entry.Impl(engine)) goto fail
                //
                // backtrackable builtins (between/3, append/3,
                // repeat/0, retract/1, …) push a CP whose resume calls
                // ResumeAtReturnPc(returnPc) — the returnPc is captured at
                // first invocation as engine.BuiltinReturnPc. The IL emit
                // here allocates a resume cursor and pre-sets
                // BuiltinReturnPc to that marker, so on resume the
                // dispatcher decodes the marker and re-enters this IL at
                // the post-builtin label. Non-backtrackable builtins skip
                // the cursor allocation — straight invocation.
                bool isBacktrackable = builtinEntry.IsBacktrackable;
                IlLabel? builtinResumeLabel = null;
                if (isBacktrackable)
                {
                    // region members take their cursor from the
                    // plan (keyed by pc) with the REGION's fid in the marker;
                    // standalone keeps the sequential counter.
                    int resumeCursor;
                    int markerOwnerFid;
                    if (regionCtx is not null)
                    {
                        resumeCursor = regionCtx.CursorBySite[
                            (regionCtx.CurrentMemberIndex, pc)];
                        builtinResumeLabel = regionCtx.CursorLabels[resumeCursor];
                        markerOwnerFid = regionCtx.RegionFid;
                    }
                    else
                    {
                        if (callSiteIndexCounter is null || resumeLabels is null)
                            throw new InvalidOperationException(
                                "Backtrackable builtin in IL requires callSiteIndexCounter + resumeLabels.");
                        int builtinResumeIdx = callSiteIndexCounter();
                        resumeCursor = cursorBase + builtinResumeIdx - 1;
                        builtinResumeLabel = resumeLabels[builtinResumeIdx - 1];
                        markerOwnerFid = _emitOwnerFid;
                    }
                    // engine.BuiltinReturnPc = EncodeResumeMarker(ownerFid, resumeCursor);
                    emit.LoadArgument(0);
                    EmitResumeMarker(emit, markerOwnerFid, resumeCursor);
                    EmitHelperCall(emit, EngineBuiltinReturnPcSetter);
                    CpsRecordContinuation(resumeCursor);   // ADR-061
                    NoteResumePoint(markerOwnerFid, resumeCursor, pc + OpcodeTable.Get(op).Size);   // ADR-049
                }
                if (!builtinEntry.IsFail) EmitCurrentBuiltin(emit, builtinId, pc);
                EmitBuiltinImplCall(emit, builtinId);
                emit.BranchIfFalse(failLabel);
                if (isBacktrackable)
                {
                    // After a successful first invocation, fall through.
                    // On a CP-resume, the dispatcher decodes the marker and
                    // re-invokes this IL (or the region method) with
                    // cursor=resumeCursor; the top dispatch routes it to this
                    // label, which continues the body at the post-builtin
                    // position.
                    emit.MarkLabel(builtinResumeLabel!);
                }
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.ExecuteBuiltin)
            {
                // the fused tail builtin: dispatch the
                // builtin, then Proceed. Reaches the IL only for bundle-decoded
                // predicates (the linker's Execute→ExecuteBuiltin rewrite for
                // foreigns / late-resolved builtins); non-meta entries only
                // (IsClauseBodyOpcode gates the meta forms to Tier-0). The
                // inline / region-member detectors reject this opcode, so a
                // proceed-suppressed emit site can't legitimately see it.
                if (suppressProceedReturn)
                    throw new NotSupportedException(
                        "ExecuteBuiltin at a proceed-suppressed IL emit site.");
                int tailBuiltinId = BytecodeIO.ReadInt32(code, pc + 1);
                var tailEntry = Shumway.Builtins.BuiltinsRegistry.GetById(tailBuiltinId);
                if (IsWakeBuiltin(tailEntry) && !SkipWakeTest())
                {
                    EmitWakePoint(emit, tailEntry.Arity, failLabel, pc);   // ADR-049
                    WakeTested();
                }
                if (tailEntry.IsBacktrackable)
                {
                    // Tail-return contract (mirrors the interpreter): a
                    // backtrackable builtin's ResumeAtReturnPc must land at
                    // the CALLER's continuation — the engine's current Cp —
                    // not at a cursor in this method (which would loop).
                    // A preceding Deallocate emit already restored Cp.
                    emit.LoadArgument(0);
                    emit.LoadArgument(0);
                    EmitHelperCall(emit, EngineCpGetter);
                    EmitHelperCall(emit, EngineBuiltinReturnPcSetter);
                }
                if (!tailEntry.IsFail) EmitCurrentBuiltin(emit, tailBuiltinId, pc);
                EmitBuiltinImplCall(emit, tailBuiltinId);
                emit.BranchIfFalse(failLabel);
                // Proceed. A builtin that itself threaded a tail dispatch set
                // IlTailCallPending + Pc; returning true defers to the outer
                // dispatch loop either way (it honours pending, else runs the
                // caller's continuation).
                emit.LoadConstant(true);
                EmitReturn(emit);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetStructure)
            {
                int functorId = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                int sz = OpcodeTable.Get(op).Size;

                // Fused binary-structure peephole (2026-07), the get_list twin: the
                // window must consume the whole structure — arity exactly 2 — or
                // the ops after it would read the mode state the fused call skips.
                int pc1 = pc + sz;
                int pc2 = pc1 + 5;
                if (pc2 + 5 <= end
                    && FunctorTable.Lookup(functorId).Arity == 2
                    && (jumpLabels is null
                        || (!jumpLabels.ContainsKey(pc1) && !jumpLabels.ContainsKey(pc2)))
                    && (iteElseLabels is null
                        || (!iteElseLabels.ContainsKey(pc1) && !iteElseLabels.ContainsKey(pc2))))
                {
                    var op1 = (Opcode)code[pc1];
                    var op2 = (Opcode)code[pc2];
                    bool varVar = op1 == Opcode.UnifyVariableX && op2 == Opcode.UnifyVariableX;
                    bool valVal = op1 == Opcode.UnifyValueX && op2 == Opcode.UnifyValueX;
                    if (varVar || valVal)
                    {
                        int slot1 = BytecodeIO.ReadInt32(code, pc1 + 1);
                        int slot2 = BytecodeIO.ReadInt32(code, pc2 + 1);
                        emit.LoadArgument(0);
                        EmitFunctorId(emit, functorId);
                        emit.LoadConstant(arg);
                        emit.LoadConstant(slot1);
                        emit.LoadConstant(slot2);
                        EmitHelperCall(emit, varVar
                            ? EngineGetStruct2VarXVarXMethod
                            : EngineGetStruct2ValXValXMethod);
                        emit.BranchIfFalse(failLabel);
                        pc = pc2 + 5;
                        continue;
                    }
                }

                emit.LoadArgument(0);
                EmitFunctorId(emit, functorId);
                emit.LoadConstant(arg);
                EmitHelperCall(emit, EngineGetStructureMethod);
                emit.BranchIfFalse(failLabel);
                pc += sz;
                continue;
            }
            if (op == Opcode.PutStructure)
            {
                int functorId = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                emit.LoadArgument(0);
                EmitFunctorId(emit, functorId);
                emit.LoadConstant(arg);
                EmitHelperCall(emit, EnginePutStructureMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutStructureR)   // ADR-020
            {
                int functorId = BytecodeIO.ReadInt32(code, pc + 1);
                int packed = BytecodeIO.ReadInt32(code, pc + 5);
                emit.LoadArgument(0);
                EmitFunctorId(emit, functorId);
                emit.LoadConstant(packed & 0xFFFFFF);
                emit.LoadConstant(packed >> 24);
                EmitHelperCall(emit, EnginePutStructureReservedMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutListR)   // ADR-020
            {
                int arg = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                emit.LoadConstant(arg);
                EmitHelperCall(emit, EnginePutListReservedMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.UnifyAtom)
            {
                int atomId = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                EmitAtomId(emit, atomId);
                EmitHelperCall(emit, CellAtomMethod);
                EmitHelperCall(emit, EngineUnifyArgCellMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.UnifyInteger)
            {
                int value = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                emit.LoadConstant((long)value);
                EmitHelperCall(emit, CellIntMethod);
                EmitHelperCall(emit, EngineUnifyArgCellMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.UnifyNil)
            {
                emit.LoadArgument(0);
                emit.LoadConstant(AtomTable.EmptyListId);
                EmitHelperCall(emit, CellAtomMethod);
                EmitHelperCall(emit, EngineUnifyArgCellMethod);
                emit.BranchIfFalse(failLabel);
                pc += 1;
                continue;
            }
            if (op == Opcode.UnifyVariableX)
            {
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                emit.LoadConstant(slot);
                EmitHelperCall(emit, EngineUnifyVariableXMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.UnifyStructure)   // ADR-019
            {
                int functorId = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                EmitFunctorId(emit, functorId);
                EmitHelperCall(emit, EngineUnifyStructureMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.UnifyList)   // ADR-019
            {
                emit.LoadArgument(0);
                EmitHelperCall(emit, EngineUnifyListMethod);
                emit.BranchIfFalse(failLabel);
                pc += 1;
                continue;
            }
            if (op == Opcode.UnifyValueX)
            {
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                emit.LoadConstant(slot);
                EmitHelperCall(emit, EngineUnifyValueXMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.UnifyVariableY)
            {
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                emit.LoadConstant(slot);
                EmitHelperCall(emit, EngineUnifyVariableYMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.UnifyValueY)
            {
                int slot = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                emit.LoadConstant(slot);
                EmitHelperCall(emit, EngineUnifyValueYMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.UnifyVoid)
            {
                int count = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                emit.LoadConstant(count);
                EmitHelperCall(emit, EngineUnifyVoidMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetList)
            {
                int arg = BytecodeIO.ReadInt32(code, pc + 1);
                int sz = OpcodeTable.Get(op).Size;

                // Fused cons peephole (2026-07): `get_list; unify_*_x; unify_variable_x`
                // — the complete match/build of one cons — becomes one Activation call
                // (see GetListVarXVarX / GetListValXVarX). Only when the whole window
                // is inside this range and no ADR-025 label lands mid-window (a branch
                // into the middle would skip the fused prefix).
                int pc1 = pc + sz;
                int pc2 = pc1 + 5;               // unify_*_x is 1 + 4 bytes
                if (pc2 + 5 <= end
                    && (jumpLabels is null
                        || (!jumpLabels.ContainsKey(pc1) && !jumpLabels.ContainsKey(pc2)))
                    && (iteElseLabels is null
                        || (!iteElseLabels.ContainsKey(pc1) && !iteElseLabels.ContainsKey(pc2)))
                    && (Opcode)code[pc2] == Opcode.UnifyVariableX)
                {
                    var op1 = (Opcode)code[pc1];
                    if (op1 is Opcode.UnifyVariableX or Opcode.UnifyValueX)
                    {
                        int slot1 = BytecodeIO.ReadInt32(code, pc1 + 1);
                        int slot2 = BytecodeIO.ReadInt32(code, pc2 + 1);
                        if (TryEmitGetList(emit, op1 == Opcode.UnifyVariableX
                                ? ListWindow.VarXVarX : ListWindow.ValXVarX,
                            arg, slot1, slot2, failLabel,
                            mayHoldBareCell: jumpLabels is { Count: > 0 } || iteElseLabels is { Count: > 0 }
                                || !ReadFromATerm(code, start, pc, slot1)))
                        {
                            pc = pc2 + 5;
                            continue;
                        }
                        emit.LoadArgument(0);
                        emit.LoadConstant(arg);
                        emit.LoadConstant(slot1);
                        emit.LoadConstant(slot2);
                        EmitHelperCall(emit, op1 == Opcode.UnifyVariableX
                            ? EngineGetListVarXVarXMethod
                            : EngineGetListValXVarXMethod);
                        emit.BranchIfFalse(failLabel);
                        pc = pc2 + 5;
                        continue;
                    }
                }

                int windowEnd = TryEmitGetListWindow(emit, code, pc, end, arg, LabelAt, failLabel);
                if (windowEnd >= 0)
                {
                    pc = windowEnd;
                    continue;
                }
                if (!TryEmitGetList(emit, ListWindow.Plain, arg, 0, 0, failLabel))
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(arg);
                    EmitHelperCall(emit, EngineGetListMethod);
                    emit.BranchIfFalse(failLabel);
                }
                pc += sz;
                continue;
            }
            if (op == Opcode.PutList)
            {
                int arg = BytecodeIO.ReadInt32(code, pc + 1);
                emit.LoadArgument(0);
                emit.LoadConstant(arg);
                EmitHelperCall(emit, EnginePutListMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetPstr)
            {
                int literalId = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                emit.LoadArgument(0);
                EmitPstrLiteral(emit, _ilStringPool![literalId]);
                emit.LoadConstant(arg);
                EmitHelperCall(emit, _persistPatches is null ? IlGetPstrLiteralHelperMethod : IlGetPstrHelperMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutPstr)
            {
                int literalId = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                emit.LoadArgument(0);
                EmitPstrLiteral(emit, _ilStringPool![literalId]);
                emit.LoadConstant(arg);
                EmitHelperCall(emit, _persistPatches is null ? IlPutPstrLiteralHelperMethod : IlPutPstrHelperMethod);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.PutBlit)   // ADR-063
            {
                int imageId = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                emit.LoadArgument(0);
                if (_persistPatches is null)
                {
                    // The image itself, in the method's table.
                    emit.LoadLiteral(_ilImagePool![imageId]);
                    emit.LoadConstant(arg);
                    EmitHelperCall(emit, IlPutBlitLiteralHelperMethod);
                }
                else
                {
                    // The process's table, by the id the loader's patch bakes.
                    EmitImageId(emit, imageId);
                    emit.LoadConstant(arg);
                    EmitHelperCall(emit, IlPutBlitGlobalHelperMethod);
                }
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.GetBlit)   // ADR-063, heads
            {
                int imageId = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                int skip = BytecodeIO.ReadInt32(code, pc + 9);
                jumpLabels ??= new Dictionary<int, IlLabel>();
                if (!jumpLabels.TryGetValue(skip, out var skipLabel))
                {
                    skipLabel = emit.DefineLabel($"blit_skip_{skip}_{NextLabelSeq()}");
                    jumpLabels[skip] = skipLabel;
                }
                // The register holding the term itself, the common case of a
                // read: the stream at once, the helper for the rest (a
                // reference to follow, a variable to bind to the copy).
                IlLabel? bound = null;
                var blitRf = RegisterFileOf(emit);
                if (blitRf is not null && _ilImagePool is not null && (uint)imageId < (uint)_ilImagePool.Count)
                {
                    bound = emit.DefineLabel($"blit_bound_{NextLabelSeq()}");
                    var bits = blitRf.Temp(typeof(long), KU + 3);
                    EmitLoadEngineField(emit, EngRegisters);
                    emit.LoadConstant(arg);
                    emit.LoadElement<Cell>();
                    emit.LoadField(CellDataField);
                    emit.StoreLocal(bits);
                    EmitTagIs(emit, bits, _ilImagePool[imageId].Root);
                    emit.BranchIfTrue(bound);
                }
                emit.LoadArgument(0);
                if (_persistPatches is null)
                {
                    emit.LoadLiteral(_ilImagePool![imageId]);
                    emit.LoadConstant(arg);
                    EmitHelperCall(emit, IlGetBlitLiteralHelperMethod);
                }
                else
                {
                    EmitImageId(emit, imageId);
                    emit.LoadConstant(arg);
                    EmitHelperCall(emit, IlGetBlitGlobalHelperMethod);
                }
                emit.BranchIfTrue(skipLabel);
                if (bound is not null) emit.MarkLabel(bound);
                TryBeginReadUnit(emit, code, pc, skipLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.UnifyBlit)   // ADR-063, heads
            {
                int imageId = BytecodeIO.ReadInt32(code, pc + 1);
                int arg = BytecodeIO.ReadInt32(code, pc + 5);
                int target = BytecodeIO.ReadInt32(code, pc + 9);
                if (IlRegionCost.MatcherSites(code).Contains(pc))
                {
                    // The matcher does the part's whole stream: the IL goes on
                    // at the target, and the stream between is not emitted.
                    emit.LoadArgument(0);
                    if (_persistPatches is null)
                    {
                        emit.LoadLiteral(_ilImagePool![imageId]);
                        emit.LoadConstant(arg);
                        EmitHelperCall(emit, IlUnifyBlitLiteralHelperMethod);
                    }
                    else
                    {
                        EmitImageId(emit, imageId);
                        emit.LoadConstant(arg);
                        EmitHelperCall(emit, IlUnifyBlitGlobalHelperMethod);
                    }
                    emit.BranchIfFalse(failLabel);
                    pc = target;
                    continue;
                }
                // The stream's code: the mark skips it, as skip_if_copied does.
                // The site is noted for the region's compaction.
                _streamSites?.Add((code, pc));
                jumpLabels ??= new Dictionary<int, IlLabel>();
                if (!jumpLabels.TryGetValue(target, out var streamEnd))
                {
                    streamEnd = emit.DefineLabel($"part_skip_{target}_{NextLabelSeq()}");
                    jumpLabels[target] = streamEnd;
                }
                if (TryBeginReadUnit(emit, code, pc, streamEnd))
                {
                    EmitReadMarkTest(emit);
                }
                else
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(arg);
                    EmitHelperCall(emit, IlIsCopiedHelperMethod);
                    emit.BranchIfTrue(streamEnd);
                }
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.SkipIfCopied)   // ADR-063, heads
            {
                int reg = BytecodeIO.ReadInt32(code, pc + 1);
                int target = BytecodeIO.ReadInt32(code, pc + 5);
                jumpLabels ??= new Dictionary<int, IlLabel>();
                if (!jumpLabels.TryGetValue(target, out var partLabel))
                {
                    partLabel = emit.DefineLabel($"part_skip_{target}_{NextLabelSeq()}");
                    jumpLabels[target] = partLabel;
                }
                if (TryBeginReadUnit(emit, code, pc, partLabel))
                {
                    EmitReadMarkTest(emit);
                }
                else
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(reg);
                    EmitHelperCall(emit, IlIsCopiedHelperMethod);
                    emit.BranchIfTrue(partLabel);
                }
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.Call)
            {
                // Non-tail Call — threaded: Cp is set to a resume marker
                // and control tail-transfers to the callee; a backtrack
                // re-enters this delegate at the post-call cursor.
                int siteFunctorId = FindCallSiteFunctorId(callSites, pc);
                if (siteFunctorId < 0)
                    throw new InvalidOperationException(
                        $"Call opcode at pc={pc} has no matching call site in the predicate's metadata.");
                siteFunctorId = CallTarget(siteFunctorId, calleeMap);

                // multi-clause fact inline (gated SHUMWAY_INLINE_FACTS).
                // Emit the callee fact's clause chain in-method instead of the
                // trampoline: each clause pushes a CP (this delegate @ the
                // alternative cursor) then head-matches the call args; a match
                // branches to the continuation (the post-call code), a head-match
                // failure returns false → backtrack pops the CP → re-enters this
                // delegate at the alternative cursor → next clause.
                if (inlineSites is not null && inlineSites.TryGetValue(pc, out var inl))
                {
                    if (!SkipWakeTest())
                    {
                        EmitWakePoint(emit, FunctorTable.Lookup(siteFunctorId).Arity, failLabel, pc);   // ADR-049
                        WakeTested();
                    }
                    EmitInlinedFact(emit, inl, failLabel, emitSelfDelegate!, calleeMap);
                    if (callSiteIndexCounter is not null && resumeLabels is not null)
                    {
                        // The inlined call has no trampoline resume; mark its
                        // (dead) resume label so the cursor switch's branch to it
                        // is well-formed, exactly as the leaf path does.
                        int inlSiteIdx = callSiteIndexCounter();
                        emit.MarkLabel(resumeLabels[inlSiteIdx - 1]);
                    }
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }

                // Inline-rule case 2: inline a single-clause rule that
                // makes user calls and/or cuts. Set B0 = engine.B at the inline
                // entry so the body's deep cut (allocate_get_level / get_level)
                // captures this barrier — the inlined cut then prunes only the
                // body's own choice points, not the caller's. The body is emitted
                // with the CALLER's threading context, so its non-tail calls take
                // forward-resume cursors in the caller's space (already counted
                // into callSiteCount); its proceed/deallocate_proceed is suppressed
                // so control falls through to the post-call continuation.
                if (ruleInlineSites is not null
                    && ruleInlineSites.TryGetValue(pc, out var ruleCallee)
                    && callSiteIndexCounter is not null && resumeLabels is not null)
                {
                    if (!SkipWakeTest())
                    {
                        EmitWakePoint(emit, ruleCallee.Arity, failLabel, pc);   // ADR-049
                        WakeTested();
                    }
                    emit.LoadArgument(0);                    // engine.SetB0(engine.B)
                    emit.LoadArgument(0);
                    EmitHelperCall(emit, EngineBGetter);
                    EmitHelperCall(emit, EngineSetB0Method);
                    var ruleScope = PushScope(new LeafScope
                    {
                        Callee = ruleCallee, CallerPcAfter = pc + OpcodeTable.Get(op).Size,
                    });
                    EmitClauseBody(emit, ruleCallee.BytecodeUnfused, 0, ruleCallee.BytecodeUnfused.Length,
                        failLabel, ruleCallee.CallSites,
                        callSiteIndexCounter: callSiteIndexCounter,
                        resumeLabels: resumeLabels,
                        emitSelfDelegate: emitSelfDelegate,
                        calleeMap: calleeMap,
                        suppressProceedReturn: true,
                        cursorBase: cursorBase);
                    PopScope(ruleScope);
                    // Consume + mark the dead resume cursor reserved for this
                    // Call site (no marker is ever set for it — the rule is
                    // inlined — but the cursor switch has a slot, so the label
                    // must be marked to keep the IL well-formed).
                    int ruleSiteIdx = callSiteIndexCounter();
                    emit.MarkLabel(resumeLabels[ruleSiteIdx - 1]);
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }

                // ADR-031 G2 — a CP-free guard's call to a fail-direct callee
                // (multi-clause and/or self-tail-recursive; see
                // TryDescribeFailDirectCallee) is inlined as a sequential
                // alternative chain with an in-place loop, so its failure is a
                // direct branch to the guard's fail label. Only active from
                // CP-free guard slices (forceLeafRuleInline).
                //
                // ADR-033 — with the continuation-stack mechanism on, the
                // callee's code is not duplicated here: the site pushes its
                // packed (ok, fail) continuation cursors and branches to the
                // one shared per-method copy; the copy's epilogues pop and
                // dispatch back through the continuation switch.
                if (forceLeafRuleInline && calleeMap is not null
                    && calleeMap.TryGetValue(siteFunctorId, out var fdCallee)
                    && !(IsLeafPredicate(fdCallee) || IsInlinableLeafRule(fdCallee))
                    && TryDescribeFailDirectCallee(fdCallee, calleeMap, out var fdClauses, out _))
                {
                    if (!SkipWakeTest())
                    {
                        EmitWakePoint(emit, fdCallee.Arity, failLabel, pc);   // ADR-049
                        WakeTested();
                    }
                    if (CpFreeGuardContinuations && guardContCtx is not null)
                    {
                        var okLbl = emit.DefineLabel($"gc_ok{lt}_{pc}");
                        int okCur = guardContCtx.AllocCursor(okLbl);
                        int failCur = guardContCtx.AllocCursor(failLabel);
                        RegisterContSite(guardContCtx, okCur, pc + OpcodeTable.Get(op).Size);   // ADR-049
                        emit.LoadArgument(0);
                        emit.LoadConstant((okCur << 16) | failCur);
                        EmitHelperCall(emit, EnginePushGuardContMethod);
                        emit.Branch(GetOrAddGuardContCopy(emit, guardContCtx, fdCallee));
                        emit.MarkLabel(okLbl);
                    }
                    else
                    {
                        EmitFailDirectCalleeInline(emit, fdCallee, fdClauses!,
                            failLabel, calleeMap, $"{lt}_fd{pc}", guardContCtx,
                            callerPcAfter: pc + OpcodeTable.Get(op).Size);
                    }
                    if (callSiteIndexCounter is not null && resumeLabels is not null)
                    {
                        // Dead resume cursor for this inlined site (see the
                        // leaf-inline path above).
                        int fdSiteIdx = callSiteIndexCounter();
                        emit.MarkLabel(resumeLabels[fdSiteIdx - 1]);
                    }
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }

                // Inlining: if the callee is a small static
                // leaf, emit its body opcodes inline instead of routing
                // through IlCallHelper.Run. Leaves push no CPs so no
                // meta-CP is needed; the post-call label still gets
                // marked for any outer logic but no choice point lives
                // there.
                // ADR-034 — a dynamic snapshot may be inlined only under the
                // checked-guard machinery (forceLeafRuleInline slices, whose
                // recognizer collected the fid for the clause-entry staleness
                // test); in any other position it takes the threaded by-fid
                // call, which dispatches against the live dynamic.
                if (calleeMap is not null
                    && calleeMap.TryGetValue(siteFunctorId, out var calleePred)
                    && (!calleePred.IsDynamicSnapshot || forceLeafRuleInline)
                    && (IsLeafPredicate(calleePred)
                        || ((InlineLeafRules || forceLeafRuleInline)
                            && IsInlinableLeafRule(calleePred))))
                {
                    if (!SkipWakeTest())
                    {
                        EmitWakePoint(emit, calleePred.Arity, failLabel, pc);   // ADR-049
                        WakeTested();
                    }
                    // The callee's pc-named locals must not collide with the
                    // caller's (both pc spaces start at 0) — salt per site.
                    var leafScope = PushScope(new LeafScope
                    {
                        Callee = calleePred, CallerPcAfter = pc + OpcodeTable.Get(op).Size,
                    });
                    EmitClauseBody(emit, calleePred.BytecodeUnfused, 0, calleePred.BytecodeUnfused.Length,
                        failLabel, Array.Empty<CallSite>(),
                        calleeMap: calleeMap, suppressProceedReturn: true,
                        localSalt: $"{lt}_inl{pc}");
                    PopScope(leafScope);
                    if (callSiteIndexCounter is not null && resumeLabels is not null)
                    {
                        int leafSiteIdx = callSiteIndexCounter();
                        // Leaves leave no CPs behind, so under threading
                        // they don't set a resume marker; the
                        // cursor=leafSiteIdx entry is never invoked.
                        // Mark the resume label anyway so the cursor
                        // switch's branch has a target (dead code but
                        // keeps the IL well-formed).
                        emit.MarkLabel(resumeLabels[leafSiteIdx - 1]);
                    }
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }

                // Threaded non-tail Call: we tail-call to the callee (same machinery `Execute`
                // uses) and set Cp to a resume marker that the bytecode
                // interpreter will recognise when the callee Proceeds.
                // The marker encodes (this delegate's functor id,
                // siteIdx), so the dispatcher knows to re-invoke us at
                // the forward-resume cursor. No recursive C# stack
                // frame, and deliberately no meta-CP push: backtracking
                // through the callee's CPs naturally lands at the
                // caller's marker again — the CP cascade alone carries
                // the semantics.
                if (callSiteIndexCounter is null || resumeLabels is null)
                    throw new InvalidOperationException(
                        "Threaded non-tail Call requires callSiteIndexCounter + "
                        + "resumeLabels for forward-resume cursor allocation "
                        + $"(owner {DescribeFid(_emitOwnerFid)}, pc={pc}, "
                        + $"callee {DescribeFid(siteFunctorId)}, salt='{lt}', "
                        + $"force={forceLeafRuleInline}, region={regionCtx is not null}).");

                int siteIdx = callSiteIndexCounter();
                // the cursor encoded in the resume marker is
                // cursorBase-relative — single-clause-meta-CP uses
                // cursorBase=1 (cursors 1..M), TryMeElseChain uses
                // cursorBase=N (cursors N..N+M-1, leaving 0..N-1 for
                // clause entries). The label array index stays 0-based
                // either way.
                int resumeCursor = cursorBase + siteIdx - 1;

                // engine.SetB0(engine.B);  — cut barrier for the callee
                emit.LoadArgument(0);
                emit.LoadArgument(0);
                EmitHelperCall(emit, EngineBGetter);
                EmitHelperCall(emit, EngineSetB0Method);

#if DEBUG
                if (DebugMode)
                {
                    int calleeArity = ResolveCalleeArity(siteFunctorId);
                    emit.LoadArgument(0);
                    emit.LoadConstant(_emitOwnerFid);
                    emit.LoadConstant(siteFunctorId);
                    emit.LoadConstant(calleeArity);
                    emit.LoadConstant(pc);
                    EmitHelperCall(emit, DbgCheckPreCallMethod);
                }
#endif

                // engine.SetCp(EncodeResumeMarker(ownerFid, resumeCursor));
                emit.LoadArgument(0);
                EmitResumeMarker(emit, _emitOwnerFid, resumeCursor);
                EmitHelperCall(emit, EngineSetCpMethod);
                CpsRecordContinuation(resumeCursor);   // ADR-061
                // Fact tables: answered, the call goes on at its
                // resume label as when the callee returns.
                if (IsDynamicCallee(calleeMap, siteFunctorId))
                {
                    emit.LoadArgument(0);
                    EmitResumeMarker(emit, _emitOwnerFid, resumeCursor);
                    EmitHelperCall(emit, EngineBuiltinReturnPcSetter);
                    EmitFactCall(emit, siteFunctorId, failLabel, resumeLabels[siteIdx - 1]);
                }
                if (!EmitCpsCall(emit, siteFunctorId))
                {
                    // engine.SetPc(callee entry marker): a constant of this
                    // method (a sentinel when persisted), not a lookup per call.
                    // The dispatcher routes the marker to the callee's IL delegate
                    // (by functor id, cursor 0 = entry) or falls back to its WAM
                    // address — no resolution through the callee's WAM address here.
                    emit.LoadArgument(0);
                    EmitResumeMarker(emit, siteFunctorId, 0);
                    EmitHelperCall(emit, EngineSetPcMethod);

                    // engine.IlTailCallPending = true; return true.
                    emit.LoadArgument(0);
                    emit.LoadConstant(true);
                    EmitHelperCall(emit, EngineIlTailCallPendingSetter);
                    emit.LoadConstant(true);
                    EmitReturn(emit);
                }

                // Resume label — reached via the cursor switch when the
                // callee proceeds and the dispatcher decodes our
                // marker. Cursor numbering: forward-resume cursors
                // come after any clause-entry cursors the outer body
                // emitter reserved.
                emit.MarkLabel(resumeLabels[siteIdx - 1]);
                OpenResumeWindow(_emitOwnerFid, resumeCursor);   // ADR-049
                NoteResumePoint(_emitOwnerFid, resumeCursor, pc + OpcodeTable.Get(op).Size);
                CpsRecordResumePoint(resumeCursor, code, pc + OpcodeTable.Get(op).Size, end, siteIdx,
                    regionCtx is null, callSites, selfFunctorId, selfTailLabel is not null);

#if DEBUG
                if (DebugMode)
                {
                    int calleeArity = ResolveCalleeArity(siteFunctorId);
                    emit.LoadArgument(0);
                    emit.LoadConstant(_emitOwnerFid);
                    emit.LoadConstant(siteFunctorId);
                    emit.LoadConstant(calleeArity);
                    emit.LoadConstant(pc);
                    EmitHelperCall(emit, DbgCheckPostCallMethod);
                }
#endif
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.Execute)
            {
                // Tail call. The operand in the bytecode is a per-query
                // resolved address that's only valid for the link that
                // produced it; if we cached this delegate and the engine
                // re-links the program for a later query, the address
                // would point at the wrong place. So instead we look up
                // the callee's address via the engine's current functor
                // address map (set per query) using the stable functor
                // id from the call site metadata.
                int siteFunctorId = FindCallSiteFunctorId(callSites, pc);
                if (siteFunctorId < 0)
                    throw new InvalidOperationException(
                        $"Execute opcode at pc={pc} has no matching call site in the predicate's metadata.");
                siteFunctorId = CallTarget(siteFunctorId, calleeMap);

                // Un-tail. When this body is being inlined at
                // a non-tail site (suppressProceedReturn), a trailing tail Execute
                // must become a threaded non-tail call: control has to return to the
                // caller's continuation after the callee proceeds, not tail-return
                // past it. Same threading as a non-tail Call (a forward-resume cursor
                // in the caller's space, already counted by CountRuleBodyThreadedCalls
                // → +1 for the trailing Execute). Always threads (never leaf-inlines
                // the tail call) so the cursor count stays exact. In linked runtime
                // bytecode Execute targets a user predicate (a tail builtin is
                // ExecuteBuiltin), so the marker resolves to a real delegate/address.
                if (suppressProceedReturn
                    && callSiteIndexCounter is not null && resumeLabels is not null
                    && siteFunctorId != selfFunctorId)
                {
                    int untailIdx = callSiteIndexCounter();
                    int untailCursor = cursorBase + untailIdx - 1;
                    emit.LoadArgument(0);                 // engine.SetB0(engine.B)
                    emit.LoadArgument(0);
                    EmitHelperCall(emit, EngineBGetter);
                    EmitHelperCall(emit, EngineSetB0Method);
                    emit.LoadArgument(0);                 // engine.SetCp(resume marker)
                    EmitResumeMarker(emit, _emitOwnerFid, untailCursor);
                    EmitHelperCall(emit, EngineSetCpMethod);
                    CpsRecordContinuation(untailCursor);  // ADR-061
                    if (!EmitCpsCall(emit, siteFunctorId))
                    {
                        emit.LoadArgument(0);                 // engine.SetPc(callee entry marker)
                        EmitResumeMarker(emit, siteFunctorId, 0);
                        EmitHelperCall(emit, EngineSetPcMethod);
                        emit.LoadArgument(0);                 // IlTailCallPending = true; return true
                        emit.LoadConstant(true);
                        EmitHelperCall(emit, EngineIlTailCallPendingSetter);
                        emit.LoadConstant(true);
                        EmitReturn(emit);
                    }
                    // Resume → fall through to the post-inline continuation.
                    emit.MarkLabel(resumeLabels[untailIdx - 1]);
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }

                // Inlining: if the callee is a small static
                // leaf, emit its body opcodes inline instead of going
                // through the Pc-set / IlTailCallPending / outer-
                // dispatch dance. The callee's own proceed (= return
                // true) is exactly what the caller needs at the
                // tail-call site, so suppressProceedReturn stays false.
                // Never a dynamic predicate's snapshot (ADR-034): nothing here
                // tests that it is still the program's.
                if (calleeMap is not null
                    && calleeMap.TryGetValue(siteFunctorId, out var calleePredX)
                    && !calleePredX.IsDynamicSnapshot
                    && (IsLeafPredicate(calleePredX)
                        || (InlineLeafRules && IsInlinableLeafRule(calleePredX))))
                {
                    if (!SkipWakeTest())
                    {
                        EmitWakePoint(emit, calleePredX.Arity, failLabel, pc);   // ADR-049
                        WakeTested();
                    }
                    var tailScope = PushScope(new LeafScope { Callee = calleePredX, Tail = true });
                    EmitClauseBody(emit, calleePredX.BytecodeUnfused, 0, calleePredX.BytecodeUnfused.Length,
                        failLabel, Array.Empty<CallSite>(),
                        calleeMap: calleeMap, suppressProceedReturn: false);
                    PopScope(tailScope);
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }
                // Self-tail-recursion → in-method loop (GProlog-style jump).
                // When the tail call targets the predicate being emitted, the
                // recursive call's args are already in the argument registers
                // (the put_* before this Execute set them), so instead of the
                // marker / return / dispatch-loop round trip we set the cut
                // barrier, run the heap-GC safe point (the back-edge the
                // dispatch loop would otherwise run), and branch straight to the
                // method's cursor-0 entry. Skips EncodeResumeMarker, the return,
                // OnDispatch, DecodeResumeMarker, the IlByFunctorId index and the
                // indirect delegate invoke — the bulk of the per-call trampoline
                // tax. Backtracking is unaffected: choice points are still on the
                // WAM stack with their own continuations; this only changes how
                // the forward self-call reaches cursor 0. The Cp (the tail call's
                // continuation) is left as the caller set it, exactly as the
                // marker path does.
                // In a continuation method this is not a loop when the clause
                // makes a non-tail call: the branch continues with the entry's code
                // up to that call, which leaves the method. Continuing beats a
                // transfer to the entry method (an epilogue, a jump and its prologue).
                if (selfTailLabel is not null && siteFunctorId == selfFunctorId && !ColdTransfers)
                {
                    // ADR-049: the back-edge is the goal boundary the skipped
                    // dispatch-loop round trip would have provided — it
                    // already mirrors the loop's ADR-016 heap safe point, and
                    // it must mirror the loop's wake check too, or a wake
                    // queued by this iteration's head-match (an attributed
                    // list argument being decomposed) never fires and the
                    // recursion enumerates past a hook that had to stop it
                    // (freeze/2 went silently unhooked once $length_enum
                    // promoted). Inline count gate: one predicted branch per
                    // iteration when no wake pends.
                    if (!SkipWakeTest())
                    {
                        var skipWake = emit.DefineLabel($"selftail_wake_skip_{NextLabelSeq()}");
                        emit.LoadArgument(0);
                        EmitHasPendingWakeups(emit);
                        emit.BranchIfFalse(skipWake);
                        EmitRegionWakeBoundary(emit, failLabel, selfFunctorId);
                        emit.MarkLabel(skipWake);
                        WakeTested();
                    }
                    // engine.SetB0(engine.B);
                    // engine.MaybeCollectHeapAtCall(selfFunctorId);
                    emit.LoadArgument(0);
                    emit.LoadArgument(0);
                    EmitHelperCall(emit, EngineBGetter);
                    EmitHelperCall(emit, EngineSetB0Method);
                    // ADR-023: the jump enters a dynamic predicate's snapshot
                    // past the guard every other new call comes through. The
                    // due safe point answers whether the snapshot may be
                    // stale; the call then goes the way of any tail call.
                    IlLabel? staleSnapshot = null;
                    if (_emitOwnerSnapshot)
                    {
                        if (_artifact is { } compiling) compiling.SnapshotSelfTail = true;
                        staleSnapshot = emit.DefineLabel($"selftail_stale_{NextLabelSeq()}");
                        var current = emit.DefineLabel($"selftail_current_{NextLabelSeq()}");
                        // Tested as the guarded safe points test it, with no
                        // flush of a heap top held in a local: a stale
                        // snapshot makes the safe point due at any top.
                        emit.LoadArgument(0);
                        emit.Call(EngineCallSafePointDueGetter);
                        emit.BranchIfFalse(current);
                        emit.LoadArgument(0);
                        emit.LoadConstant(selfFunctorId);
                        EmitHelperCall(emit, EngineSelfTailSafePointMethod);
                        emit.BranchIfTrue(staleSnapshot);
                        emit.MarkLabel(current);
                    }
                    else
                    {
                        emit.LoadArgument(0);
                        emit.LoadConstant(selfFunctorId);
                        EmitHelperCall(emit, CallSafePointMethod);
                    }
                    // A chain predicate's cursor-0 entry re-reads the incoming
                    // cursor (arg 1) to pick clause 0; a fresh self-call must
                    // restart from clause 0, so reset it. Harmless for the
                    // indexed / single-clause entries (they branch past the
                    // cursor switch and never re-read arg 1).
                    if (resetCursorBeforeSelfTail)
                    {
                        emit.LoadConstant(0);
                        emit.StoreArgument(1);
                    }
                    emit.Branch(selfTailLabel);
                    if (staleSnapshot is null)
                    {
                        pc += OpcodeTable.Get(op).Size;
                        continue;
                    }
                    emit.MarkLabel(staleSnapshot);
                }
#if DEBUG
                if (DebugMode)
                {
                    int calleeArity = ResolveCalleeArity(siteFunctorId);
                    emit.LoadArgument(0);
                    emit.LoadConstant(_emitOwnerFid);
                    emit.LoadConstant(siteFunctorId);
                    emit.LoadConstant(calleeArity);
                    emit.LoadConstant(pc);
                    EmitHelperCall(emit, DbgCheckPreCallMethod);
                }
#endif
                // int target = IlExecuteHelper.Resolve(engine, siteFunctorId);
                // engine.SetB0(engine.B); engine.SetPc(target);
                // engine.IlTailCallPending = true; return true;
                emit.LoadArgument(0);
                emit.LoadArgument(0);
                EmitHelperCall(emit, EngineBGetter);
                EmitHelperCall(emit, EngineSetB0Method);
                // Fact tables: answered, the tail call returns as
                // a proceed does; a row's choice point comes back to the
                // caller's continuation.
                if (!suppressProceedReturn && IsDynamicCallee(calleeMap, siteFunctorId))
                {
                    emit.LoadArgument(0);
                    emit.LoadArgument(0);
                    EmitHelperCall(emit, EngineCpGetter);
                    EmitHelperCall(emit, EngineBuiltinReturnPcSetter);
                    var factAnswered = emit.DefineLabel($"factAnswered_pc{pc}_{NextLabelSeq()}");
                    var factNotTaken = emit.DefineLabel($"factNotTaken_pc{pc}_{NextLabelSeq()}");
                    EmitFactCall(emit, siteFunctorId, failLabel, factAnswered);
                    emit.Branch(factNotTaken);
                    emit.MarkLabel(factAnswered);
                    EmitCpsProceed(emit);
                    emit.LoadConstant(true);
                    EmitReturn(emit);
                    emit.MarkLabel(factNotTaken);
                }
                if (!EmitCpsCall(emit, siteFunctorId))   // ADR-061
                {
                    emit.LoadArgument(0);
                    EmitResumeMarker(emit, siteFunctorId, 0);
                    EmitHelperCall(emit, EngineSetPcMethod);
                    emit.LoadArgument(0);
                    emit.LoadConstant(true);
                    EmitHelperCall(emit, EngineIlTailCallPendingSetter);
                    emit.LoadConstant(true);
                    EmitReturn(emit);
                }
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            // ---------- ADR-018 arithmetic instruction set ----------
            // A whole a_eval sequence runs on method locals when it has an
            // integer form (TryEmitIntArithSequence); otherwise each opcode maps
            // to one static call into ArithEvalStack, the Number eval stack
            // Tier-0 uses. Operand kinds 1/2 (bigint/float literals) are
            // filtered out by IsSupportedAEval before promotion, so only kinds
            // 0 (int32), 3 (X-reg) and 4 (Y-slot) reach here.
            if (op == Opcode.AEvalPush
                && TryEmitIntArithSequence(emit, code, pc, failLabel, out int arithEnd))
            {
                pc = arithEnd;
                continue;
            }
            if (op is Opcode.AEvalPush or Opcode.AEvalBin or Opcode.AEvalUn
                or Opcode.AEvalIs or Opcode.AEvalCmp)
            {
                EmitStackArithOp(emit, code, pc, failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.AIntBin)
            {
                // ADR-049 goal boundary — the fused op reads operands
                // internally and touches no eval stack, so flush unconditionally.
                {
                int packedW = BytecodeIO.ReadInt32(code, pc + 1);
                if (WakePoints)
                    EmitArithWakePoint(emit, failLabel, pc,
                        FusedOperands(packedW, BytecodeIO.ReadInt32(code, pc + 5), BytecodeIO.ReadInt32(code, pc + 9)),
                        FusedLiveRegs(packedW, BytecodeIO.ReadInt32(code, pc + 5),
                            BytecodeIO.ReadInt32(code, pc + 9), BytecodeIO.ReadInt32(code, pc + 13)));
                else
                    EmitArithWakeFlush(emit, failLabel,
                        (packedW & 0xFF, BytecodeIO.ReadInt32(code, pc + 5)),
                        ((packedW >> 8) & 0xFF, BytecodeIO.ReadInt32(code, pc + 9)));
                }
                // Compact encoding: packed = aKind | bKind<<8 | tKind<<16 | op<<24.
                int packed = BytecodeIO.ReadInt32(code, pc + 1);
                if (CpsHotExit && ((packed >> 16) & 0xFF) != 4)
                {
                    EmitHotFusedBin(emit, packed, BytecodeIO.ReadInt32(code, pc + 5),
                        BytecodeIO.ReadInt32(code, pc + 9), BytecodeIO.ReadInt32(code, pc + 13), failLabel);
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }
                if (TryEmitFusedBinLane(emit, code, pc, failLabel))
                {
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }
                EmitArithSite(emit, pc);
                emit.LoadArgument(0);
                emit.LoadConstant((packed >> 24) & 0xFF);               // op
                emit.LoadConstant(packed & 0xFF);                       // aKind
                emit.LoadConstant(BytecodeIO.ReadInt32(code, pc + 5));  // aVal
                emit.LoadConstant((packed >> 8) & 0xFF);                // bKind
                emit.LoadConstant(BytecodeIO.ReadInt32(code, pc + 9));  // bVal
                emit.LoadConstant((packed >> 16) & 0xFF);               // tKind
                emit.LoadConstant(BytecodeIO.ReadInt32(code, pc + 13)); // tVal
                EmitHelperCall(emit, ArithFusedBinMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.AIntCmp)
            {
                {
                int packedW = BytecodeIO.ReadInt32(code, pc + 1);
                if (WakePoints)   // ADR-049
                    EmitArithWakePoint(emit, failLabel, pc,
                        FusedOperands(packedW, BytecodeIO.ReadInt32(code, pc + 5), BytecodeIO.ReadInt32(code, pc + 9)),
                        FusedLiveRegs(packedW & 0xFFFF, BytecodeIO.ReadInt32(code, pc + 5),
                            BytecodeIO.ReadInt32(code, pc + 9), 0));
                else
                    EmitArithWakeFlush(emit, failLabel,
                        (packedW & 0xFF, BytecodeIO.ReadInt32(code, pc + 5)),
                        ((packedW >> 8) & 0xFF, BytecodeIO.ReadInt32(code, pc + 9)));
                }
                // Compact encoding: packed = aKind | bKind<<8 | rel<<16.
                int packed = BytecodeIO.ReadInt32(code, pc + 1);
                if (CpsHotExit)
                {
                    EmitHotFusedCmp(emit, packed, BytecodeIO.ReadInt32(code, pc + 5),
                        BytecodeIO.ReadInt32(code, pc + 9), failLabel);
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }
                if (TryEmitFusedCmpLane(emit, code, pc, failLabel))
                {
                    pc += OpcodeTable.Get(op).Size;
                    continue;
                }
                EmitArithSite(emit, pc);
                emit.LoadArgument(0);
                emit.LoadConstant((packed >> 16) & 0xFF);               // rel
                emit.LoadConstant(packed & 0xFF);                       // aKind
                emit.LoadConstant(BytecodeIO.ReadInt32(code, pc + 5));  // aVal
                emit.LoadConstant((packed >> 8) & 0xFF);                // bKind
                emit.LoadConstant(BytecodeIO.ReadInt32(code, pc + 9));  // bVal
                EmitHelperCall(emit, ArithFusedCmpMethod);
                emit.BranchIfFalse(failLabel);
                pc += OpcodeTable.Get(op).Size;
                continue;
            }
            if (op == Opcode.Proceed)
            {
                // In inlined-Call mode the caller has more body after the
                // inlined block; skip the return and fall through to the
                // next opcode in the caller's stream. In normal mode (and
                // in inlined-Execute mode) proceed = return true.
                if (!suppressProceedReturn)
                {
                    EmitCpsProceed(emit);   // ADR-061
                    emit.LoadConstant(true);
                    EmitReturn(emit);
                }
                pc += 1;
                continue;
            }
            throw new NotSupportedException(
                $"IL emission hit unsupported opcode 0x{(byte)op:X2} at pc={pc}.");
        }
        // The last instruction's effect on the queue, for what the caller
        // emits after this slice (a guard's commit, the body after it).
        if (wakePrev >= 0 && !WakeNeutral(code, wakePrev, end)) _wakeClean = false;
    }

    // ============================================================================
    // Shape 2: switch_on_atom indexed multi-clause
    // ============================================================================

    /// <summary>The result of parsing an indexed-atom predicate's
    /// bytecode: each clause's first-arg atom id and the byte offset of
    /// its body in the bytecode. Used both as a "yes I can compile this"
    /// signal and as the dispatch table the IL emission consumes.</summary>
    private sealed record IndexedAtomClause(int AtomId, int BodyStart, int BodyEnd, bool IsTrivial);

    private sealed class IndexedAtomInfo
    {
        public required IReadOnlyList<IndexedAtomClause> Clauses { get; init; }
        /// <summary>True iff every clause's body is the trivial
        /// <c>get_atom + proceed</c> shape. Trivial bodies
        /// don't need an actual body emit — the switch_on_atom
        /// dispatch already matched the atom, so on a ground-key hit
        /// we just return true. Non-trivial bodies emit
        /// the body via <see cref="EmitClauseBody"/>.</summary>
        public required bool AllTrivial { get; init; }
    }

    /// <summary>Per-clause layout extracted from a try_me_else chain:
    /// the [start, end) byte offsets of each clause's body
    /// in the predicate's bytecode. Cursor N during IL dispatch runs
    /// the body at <c>Clauses[N]</c>.</summary>
    /// <summary>ADR-061: the fewest clauses the predicate's bytecode gives a
    /// call to try, whatever its arguments: every way through its index that
    /// reaches a clause counts, and the shortest chain is the answer. With no
    /// index it is all of them; with one that tells every clause apart, one.</summary>
    public static int ClausesACallTries(CompiledPredicate predicate)
    {
        byte[] code = predicate.BytecodeUnfused;
        if (code.Length == 0) return 1;
        int least = int.MaxValue;
        var seen = new HashSet<int>();
        var pending = new Stack<int>();
        pending.Push(0);
        while (pending.Count > 0)
        {
            int pc = pending.Pop();
            if ((uint)pc >= (uint)code.Length || !seen.Add(pc)) continue;
            var op = (Opcode)code[pc];
            if (IlIndexGraph.IsSwitch(op))
            {
                foreach (int target in IlIndexGraph.SwitchTargets(code, predicate.SwitchTables, pc))
                    pending.Push(target);
                continue;
            }
            int tried = op switch
            {
                Opcode.Fail => 0,
                Opcode.Try => ClausesOfTryBlock(code, pc),
                Opcode.TryMeElse => ClausesOfMeElseChain(code, pc),
                _ => 1,
            };
            if (tried > 0 && tried < least) least = tried;
        }
        return least == int.MaxValue ? 1 : least;
    }

    // try, retry ..., trust: one instruction a clause, one after the other.
    private static int ClausesOfTryBlock(byte[] code, int pc)
    {
        int clauses = 1;
        pc += OpcodeTable.Get(Opcode.Try).Size;
        int retry = OpcodeTable.Get(Opcode.Retry).Size;
        while (pc < code.Length && (Opcode)code[pc] == Opcode.Retry)
        {
            clauses++;
            pc += retry;
        }
        return pc < code.Length && (Opcode)code[pc] == Opcode.Trust ? clauses + 1 : clauses;
    }

    // try_me_else and retry_me_else name the next clause's own instruction.
    private static int ClausesOfMeElseChain(byte[] code, int pc)
    {
        int clauses = 0;
        while (pc < code.Length)
        {
            var op = (Opcode)code[pc];
            if (op == Opcode.TrustMe) return clauses + 1;
            if (op is not (Opcode.TryMeElse or Opcode.RetryMeElse)) break;
            clauses++;
            int next = BytecodeIO.ReadInt32(code, pc + 1);
            if (next <= pc) break;
            pc = next;
        }
        return Math.Max(1, clauses);
    }

    private sealed class TryMeElseChainInfo
    {
        public required IReadOnlyList<(int Start, int End)> Clauses { get; init; }
    }

    /// <summary>Recognises the classical non-indexed multi-clause shape
    /// <c>try_me_else / retry_me_else* / trust_me</c> with each clause
    /// body in the IL subset. This is the WAM compiler's output for
    /// multi-clause predicates that don't take first-argument indexing
    /// (e.g. arity 0, or every clause's first arg is a variable). When
    /// recognised, <paramref name="info"/> reports the per-clause body
    /// byte ranges so <see cref="CompileTryMeElseChain"/> can emit a
    /// cursor switch + IL choice points.</summary>
    private static bool TryDescribeTryMeElseChain(
        CompiledPredicate predicate,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap,
        out TryMeElseChainInfo? info)
    {
        // memoized per predicate (see IlShapeMemo): the
        // structural walk runs once; the calleeMap-dependent Call check is
        // re-applied per call.
        if (predicate.IlTryMeElseShapeMemo is not IlShapeMemo memo)
        {
            var deps = new IlShapeDeps();
            TryDescribeTryMeElseChainStructural(predicate, deps, out var raw);
            memo = new IlShapeMemo(raw, deps);
            predicate.IlTryMeElseShapeMemo = memo;
        }
        return memo.Resolve(calleeMap, out info);
    }

    private static bool TryDescribeTryMeElseChainStructural(
        CompiledPredicate predicate, IlShapeDeps deps,
        out TryMeElseChainInfo? info)
    {
        info = null;
        byte[] code = predicate.BytecodeUnfused;
        if (code.Length == 0) return false;
        // First instruction must be try_me_else (size 9: opcode + bp +
        // arity). ADR-025 stage (b) — clause boundaries are derived by
        // following each dispatch opcode's address operand (try_me_else /
        // retry_me_else point at the next clause's dispatch op; trust_me is
        // the last). The previous linear scan treated every me-else-family
        // opcode as a boundary, which an inline-ITE's mid-body try_me_else /
        // trust_me would break.
        if ((Opcode)code[0] != Opcode.TryMeElse) return false;
        var clauseStarts = new List<int>();
        var boundaryPcs = new List<int>();
        int dpc = 0;
        while (true)
        {
            var dop = (Opcode)code[dpc];
            boundaryPcs.Add(dpc);
            if (dop == Opcode.TryMeElse || dop == Opcode.RetryMeElse)
            {
                clauseStarts.Add(dpc + OpcodeTable.Get(dop).Size);
                int next = BytecodeIO.ReadInt32(code, dpc + 1);
                if (next <= dpc || next >= code.Length) return false;
                dpc = next;
                continue;
            }
            if (dop == Opcode.TrustMe)
            {
                clauseStarts.Add(dpc + 1);
                break;
            }
            return false;   // chain link points at a non-dispatch opcode
        }
        if (clauseStarts.Count != predicate.ClauseCount) return false;

        // Derive (Start, End) per clause: each body ends at the next clause's
        // dispatch opcode (known exactly from the operand walk); the last runs
        // to the end of the bytecode. Validate every body opcode against the
        // IL subset (the per-clause emission walks them again to emit).
        var ranges = new List<(int, int)>(clauseStarts.Count);
        for (int i = 0; i < clauseStarts.Count; i++)
        {
            int start = clauseStarts[i];
            int end = i + 1 < clauseStarts.Count ? boundaryPcs[i + 1] : code.Length;
            if (end < start) return false;
            int pc = start;
            while (pc < end)
            {
                var op = (Opcode)code[pc];
                if (op == Opcode.Meta) { pc += 6; continue; }
                if (!IsClauseBodyOpcodeStructural(op, predicate, pc, deps)) return false;
                int size = OpcodeTable.Get(op).Size;
                if (size <= 0) return false;
                pc += size;
            }
            ranges.Add((start, end));
        }
        info = new TryMeElseChainInfo { Clauses = ranges };
        return true;
    }

    /// <summary>True iff <paramref name="op"/> is part of the IL-supported
    /// clause-body opcode set (anything that <see cref="EmitClauseBody"/>
    /// emits). Used by <see cref="TryDescribeTryMeElseChain"/> to verify
    /// each clause body fits the IL subset without re-emitting.</summary>
    private static bool IsClauseBodyOpcode(
        Opcode op, CompiledPredicate predicate, int pc,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap)
    {
        if (op == Opcode.Proceed) return true;
        if (op == Opcode.Execute) return true;
        if (op == Opcode.Call)
        {
            // Threading makes non-leaf callees uniform — the IL
            // emit sets Cp = resume marker and tail-calls; backtracking
            // through the callee's CPs naturally re-enters us at the
            // marker. No need to require IsLeafPredicate any more.
            if (calleeMap is null) return false;
            int siteFid = FindCallSiteFunctorId(predicate.CallSites, pc);
            if (siteFid < 0) return false;
            return calleeMap.ContainsKey(siteFid);
        }
        if (op == Opcode.CallBuiltin)
        {
            // call/N and '$call'/2 are IL-eligible via
            // IlMetaCallHelper.Dispatch — no longer rejected.
            return true;
        }
        if (op == Opcode.ExecuteBuiltin)
        {
            // the fused tail builtin (the linker's
            // Execute→ExecuteBuiltin rewrite for foreign / late-resolved
            // builtins in bundles). Deterministic and backtrackable entries
            // emit; a meta goal in tail position (call/N, '$call'/2) would
            // need the meta-dispatch threading with proceed-on-sync-success —
            // left Tier-0 (rare: only a tail Execute that resolved to a meta
            // builtin at link time takes this form).
            var entry = Shumway.Builtins.BuiltinsRegistry.GetById(
                BytecodeIO.ReadInt32(predicate.BytecodeUnfused, pc + 1));
            return !entry.IsCall && !entry.IsDollarCall;
        }
        if (op == Opcode.TryMeElse)
        {
            // ADR-025 stage (b) — a mid-body try_me_else is the inline-ITE
            // choice point, carrying the body-CP arity sentinel (the variable
            // discipline keeps branch state in Y slots). A dispatch-chain
            // try_me_else never reaches this filter (the describers walk
            // clause body ranges).
            return BytecodeIO.ReadInt32(predicate.BytecodeUnfused, pc + 5) == OpcodeTable.InlineIteCpArity;
        }
        if (IsAEvalOpcode(op))   // ADR-018 — gate operand kind (bigint/float lit)
            return IsSupportedAEval(predicate.BytecodeUnfused, pc);
        return IsSupportedOpcode(op);
    }

    private static int FindDispatchOpBefore(byte[] code, int clauseStart)
    {
        // Dispatch opcodes immediately precede each clauseStart except
        // for the first (which starts at pc=9, after the leading
        // try_me_else). Sizes: try_me_else 9, retry_me_else 5, trust_me 1.
        if (clauseStart == 0) return 0;
        // Walk backwards: the dispatch is either trust_me (1) or
        // retry_me_else (5). We check the byte just before clauseStart.
        if (clauseStart - 1 >= 0 && (Opcode)code[clauseStart - 1] == Opcode.TrustMe)
            return clauseStart - 1;
        if (clauseStart - 5 >= 0 && (Opcode)code[clauseStart - 5] == Opcode.RetryMeElse)
            return clauseStart - 5;
        // For clause 0, dispatch is try_me_else (9 bytes) at pc=0.
        if (clauseStart - 9 >= 0 && (Opcode)code[clauseStart - 9] == Opcode.TryMeElse)
            return clauseStart - 9;
        return clauseStart;
    }

    /// <summary>The clause ranges of a predicate whose bytecode opens with
    /// <c>switch_on_term</c> (then maybe <c>switch_on_arg</c>) and goes on
    /// to one <c>try / retry* / trust</c> chain over every clause in source
    /// order. Only the fact inliner reads them: a predicate this accepts,
    /// <see cref="TryDescribeIndexed"/> accepts too, and it compiles as the
    /// full indexed dispatch.</summary>
    private static bool TryDescribeSwitchedChain(
        CompiledPredicate predicate,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap,
        out TryMeElseChainInfo? info)
    {
        // memoized per predicate (see IlShapeMemo): the
        // structural walk runs once; the calleeMap-dependent Call check is
        // re-applied per call.
        if (predicate.IlSwitchedChainShapeMemo is not IlShapeMemo memo)
        {
            var deps = new IlShapeDeps();
            TryDescribeSwitchedChainStructural(predicate, deps, out var raw);
            // Not for a predicate the indexed shape refuses for its size: the
            // chain tries every clause, and the interpreter has the index.
            if (raw is not null && IlIndexedDispatch.IsPastCursorBudget(predicate)) raw = null;
            memo = new IlShapeMemo(raw, deps);
            predicate.IlSwitchedChainShapeMemo = memo;
        }
        return memo.Resolve(calleeMap, out info);
    }

    private static bool TryDescribeSwitchedChainStructural(
        CompiledPredicate predicate, IlShapeDeps deps,
        out TryMeElseChainInfo? info)
    {
        info = null;
        byte[] code = predicate.BytecodeUnfused;
        if (code.Length == 0) return false;
        if ((Opcode)code[0] != Opcode.SwitchOnTerm) return false;
        // ADR-025 — this legacy recogniser parses me-else boundaries with a
        // linear scan; an inline ITE (always carrying a `jump`) would be
        // MIS-parsed as a clause boundary, so reject the shape outright (the
        // operand-following TryMeElseChain / full indexed describers cover it).
        if (ContainsInlineIteOpcode(code)) return false;

        // Skip past the switch_on_term + switch_on_arg cascade.
        int pc = 0;
        while (pc < code.Length)
        {
            var op = (Opcode)code[pc];
            if (op == Opcode.SwitchOnTerm) { pc += 17; continue; }
            if (op == Opcode.SwitchOnArg) { pc += 21; continue; }
            break;
        }
        if (pc >= code.Length) return false;
        if ((Opcode)code[pc] != Opcode.Try) return false;

        // Walk the final chain: try (9) + retry* (5 each) + trust (5).
        // The address operands point at clause body Meta opcodes in
        // source order — the WAM lays out clauseBodyPos in source
        // order and the chain emit indexes into it the same way.
        var addresses = new List<int>(predicate.ClauseCount);
        addresses.Add(BytecodeIO.ReadInt32(code, pc + 1));
        pc += 9;
        bool sawTrust = false;
        while (pc < code.Length)
        {
            var op = (Opcode)code[pc];
            if (op == Opcode.Retry)
            {
                addresses.Add(BytecodeIO.ReadInt32(code, pc + 1));
                pc += 5;
                continue;
            }
            if (op == Opcode.Trust)
            {
                addresses.Add(BytecodeIO.ReadInt32(code, pc + 1));
                pc += 5;
                sawTrust = true;
                break;
            }
            // Anything else after the chain (sub-dispatches, bucket
            // chains) — we're done walking the chain, just verify
            // we already collected N entries.
            break;
        }
        if (!sawTrust) return false;
        if (addresses.Count != predicate.ClauseCount) return false;

        // Sort addresses to get source order (chain emit is already
        // in source order, but defending against future changes).
        var sorted = addresses.ToList();
        sorted.Sort();
        var ranges = new List<(int, int)>(sorted.Count);
        for (int i = 0; i < sorted.Count; i++)
        {
            int start = sorted[i];
            int end = i + 1 < sorted.Count ? sorted[i + 1] : code.Length;
            ranges.Add((start, end));
        }

        // Verify each clause body's opcodes are in the IL subset.
        // The bodies open with a Meta dbg-info marker which
        // EmitClauseBody handles as a no-op.
        foreach (var (s, e) in ranges)
        {
            int q = s;
            while (q < e)
            {
                var op = (Opcode)code[q];
                var opInfo = OpcodeTable.Get((byte)op);
                if (!opInfo.IsDefined || opInfo.Size == 0) return false;
                if (!IsClauseBodyOpcodeStructural(op, predicate, q, deps)) return false;
                q += opInfo.Size;
            }
        }

        info = new TryMeElseChainInfo { Clauses = ranges };
        return true;
    }

    /// <summary>emits IL for a fully indexed predicate,
    /// reproducing the WAM switch dispatch (O(1) key lookup) and bucket
    /// backtracking via the <see cref="IlIndexedDispatchInfo"/> chain-node
    /// model, rather than the linear walk. Clause bodies are
    /// emitted once; chain nodes set up the next-node choice point and
    /// branch to their body; a runtime resolver picks the entry node from
    /// the indexed argument.</summary>
    private PredicateDelegate CompileIndexedDispatch(
        CompiledPredicate predicate, IlIndexedDispatchInfo info,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap = null)
    {
        var self = new DelegateHolder();
        var emit = EmitWholeIndexed(predicate, info, calleeMap, self);
        if (PartsApply && IlJitLimits.Exceeded(emit, out _))
        {
            // Past the JIT's limits as one method: in parts, each within them.
            if (CompileIndexedInParts(predicate, info, calleeMap,
                    MethodLoad(emit, info)) is { } head)
                return head;
            // No cut fits. The parts' emission reset the method state
            // the tail reads, so the one method is emitted again.
            emit = EmitWholeIndexed(predicate, info, calleeMap, self);
        }
        var del = FinishEmit(emit,
        $"compile fid={predicate.FunctorId} {FidName(predicate.FunctorId)}/{predicate.Arity} clauses={predicate.ClauseCount}",
        regionTailDone: true,
        declinePastJitLimits: DeclinesPastJitLimits(predicate));
        self.Set(del);
        return del;
    }

    private static void EmitIndexedDispatchBody(
        IlEmit emit,
        CompiledPredicate predicate,
        IlIndexedDispatchInfo info,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap,
        SelfDelegateEmitter emitSelf,
        System.Type selfDelType,
        IndexedPart? part = null)
    {
        if (CpFreeIndexedCensus && part is null)
            AnalyzeIndexedBucketGuards(predicate, info, calleeMap);
        int K = info.Nodes.Count;
        int N = info.Clauses.Count;
        // ADR-031 indexed buckets — recognise the CP-free guard clauses once
        // (per clause; every node of an accepted clause routes through its
        // shared guard block via the idxnext local).
        // Head facts only outside a region: there the choice point a match
        // pushes would have to be the region's own, marker and retry plan.
        var guardPlan = PlanIndexedGuards(predicate, info, calleeMap, headFacts: true);
        var gcCtx = guardPlan is not null ? new GuardContEmitContext() : null;
        int totalCallSites = (guardPlan?.ExtraDynSites ?? 0);
        if (part is null) totalCallSites += CountNonTailCallOpcodes(predicate.BytecodeUnfused);
        else
            foreach (var (s, e) in info.Clauses)
                totalCallSites += CountNonTailCallOpcodes(predicate.BytecodeUnfused, s, e);
        // Cursor layout: 0 = initial (resolve); 1..K = chain node
        // (cursor = nodeIndex + 1); K+1.. = call-site forward resumes.
        int callBase = K + 1;

        var failLabel = emit.DefineLabel("idx_fail");
        var nodeLabels = new IlLabel[K];
        for (int n = 0; n < K; n++) nodeLabels[n] = emit.DefineLabel($"idx_node_{n}");
        var bodyLabels = new IlLabel[N];
        for (int i = 0; i < N; i++) bodyLabels[i] = emit.DefineLabel($"idx_body_{i}");
        var resumeLabels = new IlLabel[totalCallSites];
        for (int j = 0; j < totalCallSites; j++)
            resumeLabels[j] = emit.DefineLabel($"idx_call_resume_{j + 1}");

        _emitOwnerFid = predicate.FunctorId;
        _emitOwnerSnapshot = predicate.IsDynamicSnapshot;
        // ADR-049 (point 14): node n's choice point resumes at cursor n + 1.
        for (int n = 0; n < info.Nodes.Count; n++)
            if (info.Nodes[n].Pc >= 0) NoteResumePoint(_emitOwnerFid, n + 1, info.Nodes[n].Pc, alt: true);

        // CSE (mirrors the region Stage-11 hoist): every chain node's
        // PushIlChoicePoint reloads the same self-delegate — a per-push holder
        // dictionary probe on the runtime path. Hoist it to one local ahead of
        // the cursor switch (which dominates every node label, fresh and
        // backtrack re-entries); gate on ≥2 pushes so the load+store only ever
        // shrinks the per-invocation work.
        SelfDelegateEmitter effectiveSelf = emitSelf;
        int pushSites = 0;
        for (int n = 0; n < K; n++)
            if (info.Nodes[n].NextCursor >= 0) pushSites++;
        // Under WAM choice points (ADR-061) a push takes a marker, not the delegate.
        if (pushSites >= 2 && !WamCps)
        {
            var selfDelLoc = emit.DeclareLocal(selfDelType, "iselfdel");
            emitSelf(emit);
            emit.StoreLocal(selfDelLoc);
            effectiveSelf = e => e.LoadLocal(selfDelLoc);
        }

        // Self-tail-recursion target: a self Execute in a clause body branches
        // here (its args already in the argument registers) instead of the
        // marker / dispatch-loop round trip — an in-method loop. Marked before
        // the cursor-0 resolve so the loop re-runs the index decision on the
        // new arguments.
        var selfEntry = emit.DefineLabel("idx_self_entry");
        // A part has no index decision to loop back to: a call to the
        // predicate itself goes through the head, as any other call.
        IlLabel? selfTail = part is null ? selfEntry : null;

        // ---- Top: dispatch on the incoming cursor (arg 1). ----
        // one O(1) jump table (IL `switch`) over the dense cursor
        // space — 0 → entry resolve; 1..K → chain node; K+1.. → call-site
        // resume — replacing the linear compare chain every invocation (fresh
        // calls and backtrack re-entries) used to pay in full. An out-of-range
        // cursor falls through to the entry, exactly as the old chain did.
        var cursorLabels = new IlLabel[callBase + totalCallSites];
        cursorLabels[0] = selfEntry;
        for (int n = 0; n < K; n++) cursorLabels[n + 1] = nodeLabels[n];
        for (int j = 0; j < totalCallSites; j++)
            cursorLabels[callBase + j] = resumeLabels[j];
        EmitCursorSwitch(emit, cursorLabels);
        emit.Branch(selfEntry);     // cursor out of range (unreachable) → entry
        emit.MarkLabel(selfEntry);
        // cursor 0 — the initial call: decide the entry node from the indexed
        // argument. The index decision is compiled to inline IL (deref + tag
        // test + key compares branching straight to the node labels — the
        // GProlog-style compiled switch), eliminating the per-call resolver
        // (a per-engine dictionary lookup + a runtime graph walk). Falls back
        // to that resolver only when the graph can't be built.
        // ADR-061: a continuation method that starts at its resume point
        // reaches neither the decision nor the nodes.
        if (CpsPruning) { }
        else if (part is not null) emit.Branch(failLabel);   // the head decides; a part is entered at a node
        else if (!TryEmitInlineIndexResolve(emit, info, nodeLabels, failLabel))
        {
            // Fallback. The functor id is emitted through EmitFunctorId
            // so a persisted-bundle .dll gets it patched at
            // LoadBundle; for runtime promotion it's a direct ldc.i4.
            var entry = emit.DeclareLocal<int>("idx_entry");
            emit.LoadArgument(0);
            EmitFunctorId(emit, predicate.FunctorId);
            EmitHelperCall(emit, IlIndexedDispatchResolveByFidMethod);
            emit.StoreLocal(entry);
            // node indices are dense 0..K-1 → O(1) jump table
            // instead of a linear compare chain.
            emit.LoadLocal(entry);
            emit.Switch(nodeLabels);
            emit.Branch(failLabel);   // the resolver's FailCursor: no clause can match
        }

        // ---- Chain nodes: push the next-node CP (if any), run the clause body.
        //      ADR-031 indexed buckets: a node whose clause is an accepted
        //      guard skips the push — it stores the next node's engine cursor
        //      (-1 for a chain tail) in the idxnext local; the shared guard
        //      block's fail stub dispatches on it. ----
        IlLocal? idxNext = guardPlan is not null
            ? emit.DeclareLocal<int>("idxnext") : null;
        // ADR-061: in a continuation method the next node lives in the
        // activation, so the cold method can resume inside the guard.
        bool nextInField = CpsEmitting;
        void LoadNext(IlEmit e)
        {
            if (nextInField)
            {
                e.LoadArgument(0);
                e.LoadField(CpsGuardNextField);
            }
            else e.LoadLocal(idxNext!);
        }
        for (int n = 0; n < K && !CpsPruning; n++)
        {
            emit.MarkLabel(nodeLabels[n]);
            if (info.Nodes[n].Bridge >= 0)
            {
                // The chain goes on in another part: the head runs the node
                // there, entered as a retry enters it.
                part!.Head(emit);
                emit.LoadArgument(0);
                emit.LoadConstant(info.Nodes[n].Bridge);
                // IlEmit gives a call before a ret the tail. prefix.
                emit.CallVirtual(InvokeOf(selfDelType));
                EmitReturn(emit);
                continue;
            }
            int next = info.Nodes[n].NextCursor;
            if (next >= 0) CpsRecordAlternative(next + 1);
            if (guardPlan is not null && guardPlan.GuardOk[info.Nodes[n].ClauseIndex])
            {
                if (nextInField)
                {
                    emit.LoadArgument(0);
                    emit.LoadConstant(next >= 0 ? next + 1 : -1);
                    emit.StoreField(CpsGuardNextField);
                }
                else
                {
                    emit.LoadConstant(next >= 0 ? next + 1 : -1);
                    emit.StoreLocal(idxNext!);
                }
            }
            else if (next >= 0)
            {
                int alt = next + 1;
                EmitPushIlChoicePoint(emit, effectiveSelf, e => e.LoadConstant(alt), predicate.Arity, alt);
            }
            emit.Branch(bodyLabels[info.Nodes[n].ClauseIndex]);
        }

        // ---- Clause bodies, emitted once and shared across nodes. ----
        int siteCounter = 0;
        IlLabel? guardFailDispatch = null;
        for (int i = 0; i < N; i++)
        {
            if (CpsPrunedAway(info.Clauses[i].Start, info.Clauses[i].End)) continue;
            emit.MarkLabel(bodyLabels[i]);
            if (guardPlan is not null && guardPlan.GuardOk[i])
            {
                var ginfo = guardPlan.Info[i];
                int guardEnd = ginfo.CutPc;
                // ADR-034 — the guard embeds dynamic snapshots: staleness
                // tests + a fallback (CP materialized from idxnext + plain
                // guard slice + jump into the shared post-commit body).
                var dynFids = ginfo.EmbeddedDynamicFids;
                IlLabel? dynFb = null, dynBody = null;
                if (dynFids is { Count: > 0 })
                {
                    dynFb = emit.DefineLabel($"idx_dynfb_{i}");
                    dynBody = emit.DefineLabel($"idx_dynbody_{i}");
                    foreach (int df in dynFids)
                    {
                        emit.LoadArgument(0);
                        EmitFunctorId(emit, df);
                        EmitHelperCall(emit, EngineIsDynMutatedMethod);
                        emit.BranchIfTrue(dynFb);
                    }
                }
                EmitCpFreeGuardClause(emit,
                    (s, e, fl) =>
                    {
                        bool isGuardSlice = e <= guardEnd;
                        if (dynBody is not null && !isGuardSlice)
                            emit.MarkLabel(dynBody);
                        EmitClauseBody(
                            emit, predicate.BytecodeUnfused, s, e, fl, predicate.CallSites,
                            callSiteIndexCounter: () => ++siteCounter,
                            resumeLabels: resumeLabels,
                            emitSelfDelegate: effectiveSelf,
                            calleeMap: calleeMap,
                            cursorBase: callBase,
                            selfFunctorId: predicate.FunctorId,
                            selfTailLabel: selfTail,
                            forceLeafRuleInline: isGuardSlice,
                            localSalt: isGuardSlice ? $"_idxg{i}" : "",
                            guardContCtx: gcCtx,
                            wakeEntry: s == info.Clauses[i].Start ? WakeEntry.Clean : WakeEntry.Carry);
                    },
                    predicate.BytecodeUnfused, info.Clauses[i].Start, info.Clauses[i].End,
                    ginfo,
                    failLabel /* unused: dynamic dispatch */, failLabel,
                    effectiveSelf, 0 /* unused */, predicate.Arity,
                    salt: $"_idx{i}",
                    dynamicFailDispatch: () =>
                    {
                        // Guard failed: continue at the chain's next node —
                        // the engine cursor in idxnext indexes the same label
                        // array the method's cursor dispatch uses; the tail
                        // sentinel (-1) falls through the unsigned switch.
                        // One dispatch for every guard: a switch per clause
                        // makes the JIT's flow graph quadratic in the clauses.
                        if (guardFailDispatch is not null)
                        {
                            emit.Branch(guardFailDispatch);
                            return;
                        }
                        guardFailDispatch = emit.DefineLabel("idx_guard_fail");
                        emit.MarkLabel(guardFailDispatch);
                        LoadNext(emit);
                        emit.Switch(cursorLabels);
                        emit.Branch(failLabel);
                    },
                    dynamicCursor: LoadNext,
                    wakeDeopt: HasBytecode(predicate));
                if (dynFb is not null)
                {
                    emit.MarkLabel(dynFb);
                    // Materialize the skipped bucket CP (unless chain tail),
                    // then the plain un-inlined guard + cut, then join the
                    // shared post-commit body.
                    var skipPush = emit.DefineLabel($"idx_dynfb_nopush_{i}");
                    LoadNext(emit);
                    emit.LoadConstant(0);
                    emit.BranchIfLess(skipPush);
                    EmitPushIlChoicePoint(emit, effectiveSelf, LoadNext, predicate.Arity);
                    emit.MarkLabel(skipPush);
                    int cutSz = OpcodeTable.Get(
                        (Opcode)predicate.BytecodeUnfused[guardEnd]).Size;
                    EmitClauseBody(emit, predicate.BytecodeUnfused,
                        info.Clauses[i].Start, guardEnd + cutSz,
                        failLabel, predicate.CallSites,
                        callSiteIndexCounter: () => ++siteCounter,
                        resumeLabels: resumeLabels,
                        emitSelfDelegate: effectiveSelf,
                        calleeMap: calleeMap,
                        cursorBase: callBase,
                        selfFunctorId: predicate.FunctorId,
                        selfTailLabel: selfTail,
                        localSalt: $"_idxfb{i}",
                        wakeEntry: WakeEntry.Clean);
                    emit.Branch(dynBody!);
                }
                continue;
            }
            EmitClauseBody(emit, predicate.BytecodeUnfused, info.Clauses[i].Start, info.Clauses[i].End,
                failLabel, predicate.CallSites,
                callSiteIndexCounter: () => ++siteCounter,
                resumeLabels: resumeLabels,
                emitSelfDelegate: effectiveSelf,
                calleeMap: calleeMap,
                cursorBase: callBase,
                selfFunctorId: predicate.FunctorId,
                selfTailLabel: selfTail);
        }

        if (gcCtx is not null)
            EmitGuardContEpilogues(emit, gcCtx, calleeMap, failLabel);   // ADR-033

        emit.MarkLabel(failLabel);
        EmitFailReturn(emit);
    }

    /// <summary>Emits the first-/multi-argument index decision as inline IL —
    /// the compile-time-known <see cref="IndexGraph"/> walk lowered to native
    /// branches (deref + tag test + key compares), branching straight to the
    /// dispatch node labels. Replaces the per-call
    /// <see cref="IlIndexedDispatch.ResolveEntryByFunctorId"/> (a per-engine
    /// dictionary lookup + a runtime graph walk) with code the JIT keeps in
    /// registers — the GProlog-style compiled switch. Returns false (emitting
    /// nothing) when the graph can't be built, so the caller keeps the
    /// resolver-call fallback.
    ///
    /// <para>Atom / functor keys go through <see cref="EmitAtomId"/> /
    /// <see cref="EmitFunctorId"/> so a persisted bundle patches them to the
    /// runtime ids at load; integer keys are stable literals. An integer cell
    /// whose value is out of the int range simply matches no key and falls to
    /// the default — exactly the runtime walk's semantics — so no range guard
    /// is needed.</para></summary>
    private static bool TryEmitInlineIndexResolve(
        IlEmit emit, IlIndexedDispatchInfo info,
        IlLabel[] nodeLabels, IlLabel failLabel, string salt = "")
    {
        // `salt` makes the label / local names unique when several indexed members
        // share one IL method (region compilation) — empty for the standalone path.
        IndexGraph? graph = IlIndexGraph.Build(info);
        if (graph is null) return false;
        IndexNode[] gnodes = graph.Nodes;
        var gLabels = new IlLabel[gnodes.Length];
        for (int i = 0; i < gnodes.Length; i++)
            gLabels[i] = emit.DefineLabel($"idx_g{i}{salt}");

        var cellLoc = emit.DeclareLocal<Cell>($"idx_cell{salt}");
        var tmpCell = emit.DeclareLocal<Cell>($"idx_tmpcell{salt}");
        var tagLoc = emit.DeclareLocal<int>($"idx_tag{salt}");
        var keyLoc = emit.DeclareLocal<int>($"idx_key{salt}");
        var longLoc = emit.DeclareLocal<long>($"idx_long{salt}");

        IlLabel Target(IndexTarget t) => t.IsNode ? gLabels[t.Value]
            : t.Value == IlIndexedDispatch.FailCursor ? failLabel : nodeLabels[t.Value];

        // ADR-007, amendment: a keyed node's discriminator of another kind. A
        // node whose miss is its default has one target for it. Otherwise a
        // block of its own tells a bound term of a kind the index classifies,
        // a miss, from the rest, which takes the default
        // (IlIndexGraph.TargetFor decides the same).
        var unkeyedLabels = new IlLabel?[gnodes.Length];
        IlLabel Unkeyed(int i, IndexNode node) => node.MissTarget == node.DefaultTarget
            ? Target(node.DefaultTarget)
            : unkeyedLabels[i] ??= emit.DefineLabel($"idx_g{i}_unkeyed{salt}");
        void EmitUnkeyed(int i, IndexNode node)
        {
            if (unkeyedLabels[i] is not { } label) return;
            emit.MarkLabel(label);
            // Not bound yet: the whole bucket. First, since it is the case
            // that runs a bucket and the others end the call.
            EmitTagBranch(emit, tagLoc, (int)Tag.Ref, Target(node.DefaultTarget));
            IlLabel miss = Target(node.MissTarget);
            if (node.Kind == IndexNodeKind.Struct && node.Sub0 >= 0)
            {
                // Whether the table has the key of a list is known here: a
                // list goes to its target, or is a miss.
                IlLabel list = miss;
                for (int k = 0; k < node.Keys!.Length; k++)
                    if (node.Keys[k] == FunctorTable.Cons) list = Target(node.Targets![k]);
                EmitTagBranch(emit, tagLoc, (int)Tag.Lis, list);
                emit.LoadLocal(cellLoc);
                EmitHelperCall(emit, IlIsNonEmptyPstrMethod);
                emit.BranchIfTrue(list);
            }
            EmitTagBranch(emit, tagLoc, (int)Tag.Atom, miss);
            EmitTagBranch(emit, tagLoc, (int)Tag.Int, miss);
            EmitTagBranch(emit, tagLoc, (int)Tag.Float, miss);
            EmitTagBranch(emit, tagLoc, (int)Tag.Str, miss);
            EmitTagBranch(emit, tagLoc, (int)Tag.Lis, miss);
            emit.LoadLocal(cellLoc);
            EmitHelperCall(emit, IlIsNonEmptyPstrMethod);
            emit.BranchIfTrue(miss);
            emit.Branch(Target(node.DefaultTarget));
        }

        emit.Branch(gLabels[0]);

        for (int i = 0; i < gnodes.Length; i++)
        {
            emit.MarkLabel(gLabels[i]);
            IndexNode node = gnodes[i];

            // ----- Deref the tested argument into cellLoc (one level, exactly
            //       like IlIndexGraph.DerefArg). -----
            EmitLoadRegisterConst(emit, node.ArgIdx);
            emit.StoreLocal(cellLoc);
            // if cellLoc.Tag == Ref: cellLoc = engine.GetHeap(engine.Deref(cellLoc.AsHeapIndex))
            emit.LoadLocalAddress(cellLoc);
            EmitHelperCall(emit, CellTagIdGetter);
            emit.LoadConstant((int)Tag.Ref);
            var notRef = emit.DefineLabel($"idx_g{i}_notref{salt}");
            emit.UnsignedBranchIfNotEqual(notRef);
            emit.LoadArgument(0);                       // engine (receiver of GetHeap)
            emit.LoadArgument(0);                       // engine (receiver of Deref)
            emit.LoadLocalAddress(cellLoc);
            EmitHelperCall(emit, CellAsHeapIndexGetter);
            EmitHelperCall(emit, EngineDerefMethod);
            EmitHelperCall(emit, EngineGetHeapMethod);
            emit.StoreLocal(cellLoc);
            emit.MarkLabel(notRef);

            // ----- ADR-027: for a sub-argument node, walk the bounded path into
            //       the argument (list head/tail, struct arg) before keying. A
            //       miss returns a REF sentinel, so the tag test below routes it to
            //       the table default — exactly IlIndexGraph.TargetFor's semantics. -----
            if (node.Sub0 >= 0)
            {
                emit.LoadArgument(0);            // engine
                emit.LoadLocal(cellLoc);        // cell (deref'd arg)
                emit.LoadConstant(node.Sub0);
                emit.LoadConstant(node.Sub1);
                EmitHelperCall(emit, IlWalkSubOrMissMethod);
                emit.StoreLocal(cellLoc);       // cell = terminal sub-cell (or miss)
            }

            // ----- Load the (deref'd) tag once. -----
            emit.LoadLocalAddress(cellLoc);
            EmitHelperCall(emit, CellTagIdGetter);
            emit.StoreLocal(tagLoc);

            switch (node.Kind)
            {
                case IndexNodeKind.Term:
                    EmitTagBranch(emit, tagLoc, (int)Tag.Lis, Target(node.ListTarget));
                    EmitTagBranch(emit, tagLoc, (int)Tag.Str, Target(node.StructTarget));
                    EmitTagBranch(emit, tagLoc, (int)Tag.Atom, Target(node.ConstTarget));
                    EmitTagBranch(emit, tagLoc, (int)Tag.Int, Target(node.ConstTarget));
                    EmitTagBranch(emit, tagLoc, (int)Tag.Float, Target(node.ConstTarget));
                    // ADR-048: a non-empty packed list is a cons and takes the
                    // list bucket; the length guard keeps empty PSTR (= [])
                    // on the sound var chain, where the const bucket's []
                    // clauses are still reachable.
                    emit.LoadLocal(cellLoc);
                    EmitHelperCall(emit, IlIsNonEmptyPstrMethod);
                    emit.BranchIfTrue(Target(node.ListTarget));
                    emit.Branch(Target(node.VarTarget));   // Ref / anything else
                    break;

                case IndexNodeKind.Int:
                {
                    emit.LoadLocal(tagLoc);
                    emit.LoadConstant((int)Tag.Int);
                    emit.UnsignedBranchIfNotEqual(Unkeyed(i, node));
                    emit.LoadLocalAddress(cellLoc);
                    EmitHelperCall(emit, CellAsIntGetter);
                    emit.StoreLocal(longLoc);
                    int[] keys = node.Keys!;
                    for (int k = 0; k < keys.Length; k++)
                    {
                        emit.LoadLocal(longLoc);
                        emit.LoadConstant((long)keys[k]);
                        emit.BranchIfEqual(Target(node.Targets![k]));
                    }
                    emit.Branch(Target(node.MissTarget));
                    EmitUnkeyed(i, node);
                    break;
                }

                case IndexNodeKind.Atom:
                {
                    emit.LoadLocal(tagLoc);
                    emit.LoadConstant((int)Tag.Atom);
                    emit.UnsignedBranchIfNotEqual(Unkeyed(i, node));
                    emit.LoadLocalAddress(cellLoc);
                    EmitHelperCall(emit, CellAsAtomIdGetter);
                    emit.StoreLocal(keyLoc);
                    int[] keys = node.Keys!;
                    for (int k = 0; k < keys.Length; k++)
                    {
                        emit.LoadLocal(keyLoc);
                        EmitAtomId(emit, keys[k]);          // patchable in persisted bundles
                        emit.BranchIfEqual(Target(node.Targets![k]));
                    }
                    emit.Branch(Target(node.MissTarget));
                    EmitUnkeyed(i, node);
                    break;
                }

                case IndexNodeKind.Struct:
                {
                    // ADR-028: a structure node on a path keys a nested list as
                    // the cons functor. A node with a miss of its own looks a
                    // list up in its unkeyed block, off the path of a
                    // structure. A node whose miss is its default sends one to
                    // that default, where every clause of the bucket is.
                    emit.LoadLocal(tagLoc);
                    emit.LoadConstant((int)Tag.Str);
                    emit.UnsignedBranchIfNotEqual(Unkeyed(i, node));
                    // fid = engine.GetHeap(cellLoc.AsHeapIndex).AsFunctorId
                    emit.LoadArgument(0);
                    emit.LoadLocalAddress(cellLoc);
                    EmitHelperCall(emit, CellAsHeapIndexGetter);
                    EmitHelperCall(emit, EngineGetHeapMethod);
                    emit.StoreLocal(tmpCell);
                    emit.LoadLocalAddress(tmpCell);
                    EmitHelperCall(emit, CellAsFunctorIdGetter);
                    emit.StoreLocal(keyLoc);
                    int[] keys = node.Keys!;
                    for (int k = 0; k < keys.Length; k++)
                    {
                        emit.LoadLocal(keyLoc);
                        EmitFunctorId(emit, keys[k]);       // patchable in persisted bundles
                        emit.BranchIfEqual(Target(node.Targets![k]));
                    }
                    emit.Branch(Target(node.MissTarget));
                    EmitUnkeyed(i, node);
                    break;
                }
            }
        }
        return true;
    }

    private static void EmitTagBranch(
        IlEmit emit, IlLocal tagLoc, int tag, IlLabel target)
    {
        emit.LoadLocal(tagLoc);
        emit.LoadConstant(tag);
        emit.BranchIfEqual(target);
    }

    /// <summary>Emits the IL for a non-indexed multi-clause predicate
    /// (try_me_else chain). cursor 0 runs clause 1 with an IL CP push
    /// pointing at cursor 1, cursor N runs clause N+1, etc. The last
    /// clause runs without a CP push, matching the trust_me semantics.
    /// The CP push names the delegate as the indexed path does.</summary>
    private PredicateDelegate CompileTryMeElseChain(
        CompiledPredicate predicate, TryMeElseChainInfo info,
        IReadOnlyDictionary<int, CompiledPredicate>? calleeMap = null)
    {
        var self = new DelegateHolder();
        var emit = EmitWholeChain(predicate, info, calleeMap, self);
        if (PartsApply && IlJitLimits.Exceeded(emit, out _))
        {
            // Past the JIT's limits as one method: in parts, each within them.
            if (CompileChainInParts(predicate, info, calleeMap, MethodLoad(emit)) is { } first)
                return first;
            // No cut fits. The parts' emission reset the method state the
            // tail reads, so the one method is emitted again.
            emit = EmitWholeChain(predicate, info, calleeMap, self);
        }
        var del = FinishEmit(emit,
            $"compile fid={predicate.FunctorId} {FidName(predicate.FunctorId)}/{predicate.Arity} clauses={predicate.ClauseCount}",
            regionTailDone: true,
            declinePastJitLimits: DeclinesPastJitLimits(predicate));
        self.Set(del);
        return del;
    }

}
