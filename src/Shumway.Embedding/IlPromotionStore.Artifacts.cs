using Shumway.Compiler.Il;
using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>
/// Compiled code installed for a predicate, and the atoms it names (ADR-003):
/// the atom operands of every predicate the compile read, and the atoms of the
/// images its methods load. The engine claims them while the code is installed
/// and while, retired, an activation can still resume into it: through a resume
/// marker of the predicate, a compiled choice point, or a method on the stack
/// that stored its artifact (<see cref="Activation._ilArtifact"/>). A bundle's
/// code is permanent: it names no artifact and claims nothing.
/// </summary>
internal sealed class Tier1Artifact
{
    public readonly int FunctorId;
    /// <summary>The delegate as the compiler created it: what a compiled choice
    /// point names, under the engine's wrapper.</summary>
    public readonly PredicateDelegate Delegate;
    /// <summary>The code of the compile, and of its continuation methods when
    /// they were compiled apart; empty for a bundle's code.</summary>
    public IlArtifact[] Codes;
    public int[] Atoms;
    /// <summary>A bundle's code: its atoms are permanent and it names no
    /// artifact.</summary>
    public readonly bool Permanent;
    /// <summary>The bytecode the compile read, by functor: the predicate's own
    /// and every callee it looked up. Null for a bundle's code.</summary>
    public readonly Dictionary<int, CompiledPredicate>? Sources;
    /// <summary>ADR-049 (point 13): a load retired the code, which may call
    /// what the program no longer calls: a resume continues on Tier-0.</summary>
    public bool RetiredByLoad;
    /// <summary>ADR-023: the code is a dynamic predicate's snapshot that may
    /// jump to its own entry, past the guard of a new call.</summary>
    public bool SnapshotSelfTail;
    /// <summary>ADR-049 (point 16): for code that names its bytecode by
    /// address, a wasm build, the address of the predicate it was built
    /// against: a marker's payload less it is a pc of the source. -1 for code
    /// that names its points by cursor.</summary>
    public int BuildBase = -1;
    /// <summary>ADR-015, amendment of 2026-12-07: for a bundle's code of a
    /// dynamic predicate's snapshot, what the bundle says of its choice
    /// points; null otherwise.</summary>
    public BakedSnapshot? Baked;
    private Func<Activation, int, bool>? _resume;

    public Tier1Artifact(int functorId, PredicateDelegate del, IlArtifact[] codes, int[] atoms, bool permanent,
        Dictionary<int, CompiledPredicate>? sources = null)
    {
        FunctorId = functorId;
        Delegate = del;
        Codes = codes;
        Atoms = atoms;
        Permanent = permanent;
        Sources = sources;
    }

    /// <summary>What a resume into the retired code calls (ADR-054): the code,
    /// or, when a load retired it, the interpreter at the point of the bytecode
    /// the cursor stands for (<paramref name="deopt"/>).</summary>
    public Func<Activation, int, bool> ResumeVia(Func<Activation, Tier1Artifact, int, bool>? deopt)
        => _resume ??= (engine, cursor) =>
            RetiredByLoad && deopt is not null && deopt(engine, this, cursor) || Delegate(engine, cursor);

    /// <summary>The point of the bytecode a resume of the code at
    /// <paramref name="cursor"/> stands for.</summary>
    public bool TryGetPoint(int cursor, out IlResumePoint point)
    {
        foreach (var code in Codes)
            if (code.TryGetPoint(FunctorId, cursor, out point)) return true;
        point = default;
        return false;
    }

    /// <summary>The point a compiled choice point that names
    /// <paramref name="del"/> at <paramref name="cursor"/> stands for: a
    /// part's choice point names the part and a cursor of its own.</summary>
    public bool TryGetPointOf(System.Delegate del, int cursor, out IlResumePoint point)
        => TryGetPoint(IlPredicateCompiler.HeadFormOf(Delegate, del, cursor), out point);

    /// <summary>Whether an activation that stored one of <paramref name="running"/>
    /// as running, or holds one of <paramref name="held"/> in a compiled choice
    /// point, runs this code.</summary>
    public bool ReachedBy(HashSet<int> running, List<object> held)
    {
        foreach (var code in Codes)
        {
            if (running.Contains(code.Id)) return true;
            foreach (var del in code.Delegates)
                foreach (object o in held)
                    if (ReferenceEquals(o, del)) return true;
        }
        foreach (object o in held)
            if (ReferenceEquals(o, Delegate)) return true;
        if (!Permanent) return false;
        // A bundle's method names the predicate whose code it runs, negated,
        // and a region's runs those of its members: any of them may be this.
        foreach (int id in running)
            if (id < 0) return true;
        foreach (object o in held)
            if (o is System.Delegate del && IlPredicateCompiler.IsPartOf(Delegate, del)) return true;
        return false;
    }
}

/// <summary>ADR-015, amendment of 2026-12-07: a dynamic predicate's snapshot
/// a bundle brought compiled. The clauses it was compiled from, and by the
/// cursor of each choice point its code leaves, the clause the call tries
/// there.</summary>
internal sealed class BakedSnapshot
{
    public readonly Shumway.Compiler.Ast.Clause[] Clauses;
    private readonly int[] _cursors, _clauses;

    /// <param name="alternatives">Pairs of a cursor and a clause's place.</param>
    public BakedSnapshot(Shumway.Compiler.Ast.Clause[] clauses, int[] alternatives)
    {
        Clauses = clauses;
        _cursors = new int[alternatives.Length / 2];
        _clauses = new int[_cursors.Length];
        for (int i = 0; i < _cursors.Length; i++)
        {
            _cursors[i] = alternatives[2 * i];
            _clauses[i] = alternatives[2 * i + 1];
        }
        System.Array.Sort(_cursors, _clauses);
    }

    /// <summary>The place in <see cref="Clauses"/> of the clause a choice
    /// point at <paramref name="cursor"/> tries; -1 for a cursor the bundle
    /// does not name.</summary>
    public int ClauseAfter(int cursor)
    {
        int i = System.Array.BinarySearch(_cursors, cursor);
        return i >= 0 ? _clauses[i] : -1;
    }
}

public sealed partial class IlPromotionStore
{
    /// <summary>What the engine's code claims atoms through, and gives them back
    /// through (ADR-003); null when collection is off.</summary>
    internal Action<int[]>? RetainAtoms, DropAtoms;

    // Runs what the host asks for with no query running as a change of the engine's
    // (ADR-003): it claims atoms.
    internal Action<Action>? AsHostChange;

    /// <summary>The activations that may resume into this engine's compiled
    /// code.</summary>
    internal Func<IEnumerable<Activation>>? LiveActivations;

    // By functor: the code installed for it.
    private readonly Dictionary<int, Tier1Artifact> _artifacts = new();

    // Code evicted that an activation may still resume into; released when none
    // can. At most one per functor that is not a bundle's: a new install waits
    // for the retired one to go.
    private readonly List<Tier1Artifact> _retired = new();

    // Compiled code waiting for the retired code of its functor to go.
    private readonly Dictionary<int, DeferredInstall> _deferred = new();

    private sealed class DeferredInstall
    {
        public required IlPredicateCompiler.PgoCompileResult Result;
        public required CompiledPredicate Target;
        public required CalleeRecorder? Callees;
        public required bool IsDynamic;
        public required int Stamp, Epoch;
        public int Calls;
    }

    /// <summary>Installs that waited for a retired artifact of their functor.</summary>
    public int DeferredInstalls { get; private set; }

    /// <summary>Calls served on bytecode while their functor's install waited.</summary>
    public long DeferredCalls { get; private set; }

    /// <summary>Retired artifacts an activation may still resume into.</summary>
    public int RetiredArtifacts => _retired.Count;

    /// <summary>Retired artifacts released since the engine started.</summary>
    public int ReleasedArtifacts { get; private set; }

    /// <summary>The transient atoms the code installed for <paramref name="functorId"/>
    /// claims, ascending; empty for none. For diagnostics and tests.</summary>
    public IReadOnlyList<int> ClaimedAtoms(int functorId)
        => _artifacts.TryGetValue(functorId, out var artifact) ? artifact.Atoms : System.Array.Empty<int>();

    private int _releasing;

    private Tier1Artifact? RetiredOf(int functorId)
    {
        for (int i = _retired.Count - 1; i >= 0; i--)
            if (_retired[i].FunctorId == functorId) return _retired[i];
        return null;
    }

    private Func<Activation, int, bool>? RetiredResume(int functorId) => RetiredOf(functorId)?.ResumeVia(DeoptRetired);

    /// <summary>ADR-049 (point 14): the code a load retired that a choice
    /// point's marker names, when no installed code answers the marker.</summary>
    internal Tier1Artifact? LoadRetiredOf(int functorId)
        => !_artifacts.ContainsKey(functorId) && RetiredOf(functorId) is { RetiredByLoad: true } a ? a : null;

    /// <summary>Whether compiled code is installed for the functor.</summary>
    internal bool HasCodeOf(int functorId) => _artifacts.ContainsKey(functorId);

    /// <summary>Where in the program's bytecode the compiled code of the
    /// functor goes on at <paramref name="cursor"/>: a region's marker names
    /// the region, and the point the member. False for a bundle's code, which
    /// keeps no points.</summary>
    internal bool TryPlaceOf(int functorId, int cursor, out int codeFid, out int pc)
    {
        (codeFid, pc) = (functorId, -1);
        if (cursor == 0 || (_artifacts.GetValueOrDefault(functorId) ?? RetiredOf(functorId)) is not { } artifact)
            return false;
        // A wasm build names its bytecode by address.
        if (artifact.BuildBase >= 0)
        {
            pc = cursor - artifact.BuildBase;
            return pc >= 0;
        }
        if (!artifact.TryGetPoint(cursor, out var point)) return false;
        (codeFid, pc) = (point.CodeFid, point.Pc);
        return true;
    }

    /// <summary>ADR-049 (point 16): the wasm build installed for the functor
    /// was compiled against <paramref name="address"/>.</summary>
    internal void NoteBuildBase(int functorId, int address)
    {
        if (_artifacts.TryGetValue(functorId, out var a) && a.Codes.Length == 0) a.BuildBase = address;
    }

    /// <summary>ADR-049 (point 14): the code a load retired that a compiled
    /// choice point's delegate, or the delegate it wraps, belongs to. The
    /// members of a region share its code, whose points name the region: the
    /// artifact that knows <paramref name="cursor"/> answers first.</summary>
    internal Tier1Artifact? LoadRetiredOwning(System.Delegate del, int cursor)
    {
        Tier1Artifact? owner = null;
        foreach (var a in _retired)
        {
            if (!a.RetiredByLoad || !Owns(a, del)) continue;
            if (a.TryGetPoint(cursor, out _)) return a;
            owner ??= a;
        }
        return owner;
    }

    /// <summary>ADR-015, amendment of 2026-12-07: the compiled code of
    /// <paramref name="functorId"/>'s dynamic snapshot, installed or retired,
    /// that a call may still be in; null for none.</summary>
    internal List<Tier1Artifact>? SnapshotCodeOf(int functorId)
    {
        List<Tier1Artifact>? code = null;
        if (_artifacts.TryGetValue(functorId, out var installed) && IsSnapshotOf(installed))
            (code ??= new()).Add(installed);
        foreach (var a in _retired)
            if (a.FunctorId == functorId && IsSnapshotOf(a)) (code ??= new()).Add(a);
        return code;
    }

    private static bool IsSnapshotOf(Tier1Artifact a)
        => a.Baked is not null
            || a.Sources is { } sources && sources.TryGetValue(a.FunctorId, out var source)
            && source.IsDynamicSnapshot;

    // ADR-015, amendment of 2026-12-07: by functor, the snapshot of a dynamic
    // predicate a bundle brought compiled, whose calls leave choice points.
    private readonly Dictionary<int, BakedSnapshot> _bakedSnapshots = new();

    /// <summary>The bundle's code of <paramref name="functorId"/>, bound from
    /// here on, is a snapshot of its clauses that <paramref name="baked"/>
    /// describes; null for none.</summary>
    internal void NoteBakedSnapshot(int functorId, BakedSnapshot? baked)
    {
        if (baked is null) _bakedSnapshots.Remove(functorId);
        else _bakedSnapshots[functorId] = baked;
    }

    /// <summary>Whether <paramref name="del"/>, or the delegate it wraps, is
    /// code of <paramref name="artifact"/>.</summary>
    internal static bool OwnsDelegate(Tier1Artifact artifact, System.Delegate del) => Owns(artifact, del);

    /// <summary>The same for a bundle's code, whose choice points name the
    /// delegate the artifact holds, or one of its parts.</summary>
    internal static bool IsBakedDelegate(Tier1Artifact artifact, System.Delegate del)
        => ReferenceEquals(artifact.Delegate, del) || IlPredicateCompiler.PartOf(artifact.Delegate, del) >= 0;

    private static bool Owns(Tier1Artifact a, System.Delegate del)
    {
        foreach (var code in a.Codes)
            foreach (var d in code.Delegates)
                if (ReferenceEquals(d, del) || ReferenceEquals(d, del.Target)) return true;
        return false;
    }

    /// <summary>ADR-049 (point 13): hands an activation resuming code a load
    /// retired to the interpreter at the point of the bytecode the cursor
    /// stands for; false when the cursor stands for none it can enter.</summary>
    internal Func<Activation, Tier1Artifact, int, bool>? DeoptRetired;

    // The artifact of code compiled at run time: the atoms of every predicate
    // the compile read and of the images it loads. IL code names its images
    // through its artifact; a wasm module, compiled from one predicate, names
    // the images that predicate's bytecode does. A bundle's code is permanent.
    private Tier1Artifact ArtifactFor(int functorId, PredicateDelegate raw, CompiledPredicate? target,
        CalleeRecorder? callees, IlPredicateCompiler.CpsCode? cps, bool permanent = false)
    {
        var codes = CodesOf(raw, cps);
        Tier1Artifact artifact;
        if (permanent) artifact = new Tier1Artifact(functorId, raw, codes, System.Array.Empty<int>(), permanent: true);
        else
        {
            int[] atoms = AtomsOf(target, callees, codes);
            if (codes.Length == 0 && target is not null)
                atoms = Union(new List<int[]> { atoms, BytecodeImageAtoms(functorId, target) });
            artifact = new Tier1Artifact(functorId, raw, codes, atoms, permanent: false,
                SourcesOf(functorId, target, callees));
        }
        // No bytecode read: a bundle's code.
        if (target is null && _bakedSnapshots.TryGetValue(functorId, out var baked)) artifact.Baked = baked;
        return artifact;
    }

    // ADR-023: whether a snapshot's code may jump to its own entry. Code
    // compiled elsewhere, a bundle's, is taken to.
    private static bool SelfTailIn(Tier1Artifact artifact)
    {
        if (artifact.Codes.Length == 0) return true;
        foreach (var code in artifact.Codes)
            if (code.SnapshotSelfTail) return true;
        return false;
    }

    private static Dictionary<int, CompiledPredicate>? SourcesOf(int functorId, CompiledPredicate? target,
        CalleeRecorder? callees)
    {
        if (target is null) return null;
        var sources = new Dictionary<int, CompiledPredicate> { [functorId] = target };
        if (callees is not null)
            foreach (int fid in callees.LookedUp)
                if (callees.Inner.TryGetValue(fid, out var pred)) sources.TryAdd(pred.FunctorId, pred);
        return sources;
    }

    // The atoms of the images a predicate's bytecode names, from the pool its
    // compile reads.
    private int[] BytecodeImageAtoms(int functorId, CompiledPredicate target)
    {
        var images = PoolsFor(functorId, target).Images;
        if (images is null) return System.Array.Empty<int>();
        var parts = new List<int[]>();
        byte[] code = target.Bytecode;
        for (int pc = 0; pc < code.Length;)
        {
            var info = OpcodeTable.Get(code[pc]);
            if (!info.IsDefined || info.Size == 0) break;
            if ((Opcode)code[pc] is Opcode.PutBlit or Opcode.GetBlit or Opcode.UnifyBlit)
            {
                int id = BytecodeIO.ReadInt32(code, pc + 1);
                if ((uint)id < (uint)images.Count) parts.Add(PrologEngine.ImageAtomIds(images[id]));
            }
            pc += info.Size;
        }
        return Union(parts);
    }

    private static IlArtifact[] CodesOf(PredicateDelegate raw, IlPredicateCompiler.CpsCode? cps)
    {
        var code = IlPredicateCompiler.ArtifactOf(raw);
        var cpsCode = cps is null ? null : IlPredicateCompiler.ArtifactOf(cps.EntryDelegate);
        if (code is null) return cpsCode is null ? System.Array.Empty<IlArtifact>() : new[] { cpsCode };
        return cpsCode is null || ReferenceEquals(cpsCode, code) ? new[] { code } : new[] { code, cpsCode };
    }

    private static int[] AtomsOf(CompiledPredicate? target, CalleeRecorder? callees, IlArtifact[] codes)
    {
        var parts = new List<int[]>();
        if (target is not null) parts.Add(CodeAtoms.Of(target).Ids);
        if (callees is not null)
            foreach (int fid in callees.LookedUp)
                if (callees.Inner.TryGetValue(fid, out var pred)) parts.Add(CodeAtoms.Of(pred).Ids);
        foreach (var code in codes)
            foreach (var image in code.Images)
                parts.Add(PrologEngine.ImageAtomIds(image));
        return Union(parts);
    }

    // The ids of ascending, distinct arrays, ascending and distinct.
    private static int[] Union(List<int[]> parts)
    {
        int[]? only = null;
        List<int>? all = null;
        foreach (var ids in parts)
        {
            if (ids.Length == 0) continue;
            if (only is null && all is null) { only = ids; continue; }
            all ??= new List<int>(only!);
            all.AddRange(ids);
        }
        if (all is null) return only ?? System.Array.Empty<int>();
        all.Sort();
        int n = 0;
        for (int i = 0; i < all.Count; i++)
            if (n == 0 || all[i] != all[n - 1]) all[n++] = all[i];
        all.RemoveRange(n, all.Count - n);
        return all.ToArray();
    }

    // The continuation methods of an installed delegate landed: their code and
    // the atoms of their images join its artifact.
    private void NoteCpsInstalled(int functorId, IlPredicateCompiler.CpsCode cps)
    {
        if (!_artifacts.TryGetValue(functorId, out var artifact)) return;
        var cpsCode = IlPredicateCompiler.ArtifactOf(cps.EntryDelegate);
        if (cpsCode is null || System.Array.IndexOf(artifact.Codes, cpsCode) >= 0) return;
        var codes = new IlArtifact[artifact.Codes.Length + 1];
        artifact.Codes.CopyTo(codes, 0);
        codes[^1] = cpsCode;
        artifact.Codes = codes;
        var parts = new List<int[]>();
        foreach (var image in cpsCode.Images) parts.Add(PrologEngine.ImageAtomIds(image));
        int[] more = Union(parts);
        if (more.Length == 0) return;
        RetainAtoms?.Invoke(more);
        artifact.Atoms = Union(new List<int[]> { artifact.Atoms, more });
    }

    // The installed code of a functor is replaced or evicted: it may still be
    // resumed into, so it stays claimed until nothing reaches it. Retired by a
    // load, a resume into it continues on Tier-0, as does one into the code it
    // replaced earlier.
    private void RetireInstalled(int functorId, bool load = false)
    {
        if (_artifacts.Remove(functorId, out var artifact)) _retired.Add(artifact);
        if (!load) return;
        foreach (var retired in _retired)
            if (retired.FunctorId == functorId && !retired.RetiredByLoad)
            {
                retired.RetiredByLoad = true;
                MarkRunning(retired);
            }
    }

    // A method of the code may be on the stack, running the load: the next
    // test of the wake queue in it hands the activation to Tier-0.
    private void MarkRunning(Tier1Artifact artifact)
    {
        if (LiveActivations is not { } live) return;
        foreach (var activation in live())
        {
            // ADR-049 (point 16): a wasm build names no code the activation
            // stores; a chain of any activation may be running it.
            if (artifact.BuildBase >= 0)
            {
                activation.MarkCodeRetired();
                continue;
            }
            if (Names(artifact, activation.RunningArtifact)) activation.MarkCodeRetired();
            for (int i = 0; i < activation.DrainOwnerCount; i++)
                if (Names(artifact, activation.DrainOwner(i))) activation.MarkDrainOwnerRetired(i);
            for (int i = 0; i < activation.InterruptedRunCount; i++)
                if (Names(artifact, activation.InterruptedArtifact(i))) activation.MarkInterruptedRetired(i);
        }
    }

    // Whether a method naming itself by id runs code of the artifact. A
    // bundle's code names its predicate, negated (ADR-049, point 17).
    private static bool Names(Tier1Artifact artifact, int id)
    {
        if (id < 0) return -id == artifact.FunctorId;
        if (id == 0) return false;
        foreach (var code in artifact.Codes)
            if (code.Id == id) return true;
        return false;
    }

    // The ids of the compiled code a method of which is on the activation's
    // stack: the one running a builtin, and those under drains in progress.
    private static void AddRunning(Activation activation, HashSet<int> running)
    {
        if (activation.RunningArtifact is int id and not 0) running.Add(id);
        for (int i = 0; i < activation.DrainOwnerCount; i++)
            if (activation.DrainOwner(i) is int owner and not 0) running.Add(owner);
        for (int i = 0; i < activation.InterruptedRunCount; i++)
            if (activation.InterruptedArtifact(i) is int under and not 0) running.Add(under);
    }

    /// <summary>ADR-049 (point 17): the functor of code with no wake points
    /// that <paramref name="activation"/> runs and a load retired, or 0. After
    /// the builtin or the woken goal that ran the load it goes on in its old
    /// code: no test there finds the mark.</summary>
    internal int RetiredRunningWithoutWakePoints(Activation activation)
    {
        int fid = RetiredWithoutWakePoints(activation.RunningArtifact);
        for (int i = 0; i < activation.InterruptedRunCount && fid == 0; i++)
            fid = RetiredWithoutWakePoints(activation.InterruptedArtifact(i));
        return fid;
    }

    private int RetiredWithoutWakePoints(int id)
    {
        if (id < 0)
            return LoadRetiredOf(-id) is { BuildBase: < 0, Codes.Length: 0 } && _bound.Contains(-id) ? -id : 0;
        if (id > 0 && ArtifactOfCode(id) is { RetiredByLoad: true } artifact)
            foreach (var code in artifact.Codes)
                if (code.Id == id && !code.WakePoints) return artifact.FunctorId;
        return 0;
    }

    /// <summary>The artifact, installed or retired, one of whose codes has
    /// <paramref name="codeId"/>: the compile's own, which names the bytecode
    /// the code was compiled from, before a region member's alias, which shares
    /// the code and names none.</summary>
    internal Tier1Artifact? ArtifactOfCode(int codeId)
    {
        Tier1Artifact? alias = null;
        foreach (var a in _artifacts.Values)
            if (HasCode(a, codeId))
            {
                if (a.Sources is not null) return a;
                alias ??= a;
            }
        foreach (var a in _retired)
            if (HasCode(a, codeId))
            {
                if (a.Sources is not null) return a;
                alias ??= a;
            }
        return alias;
    }

    private static bool HasCode(Tier1Artifact artifact, int codeId)
    {
        foreach (var code in artifact.Codes)
            if (code.Id == codeId) return true;
        return false;
    }

    /// <summary>The bytecode that code an activation of the engine may resume
    /// into was compiled from: the sources of every artifact, installed or
    /// retired, that a resume marker of its predicate, a compiled choice point
    /// of its code, or a method of its code on the stack reaches.</summary>
    internal HashSet<CompiledPredicate>? ReachedSources()
    {
        if (LiveActivations is not { } live || (_artifacts.Count == 0 && _retired.Count == 0)) return null;
        var all = new List<Tier1Artifact>(_artifacts.Count + _retired.Count);
        foreach (var a in _artifacts.Values)
            if (a.Sources is not null) all.Add(a);
        foreach (var a in _retired)
            if (a.Sources is not null) all.Add(a);
        if (all.Count == 0) return null;
        var fids = new List<int>(all.Count);
        foreach (var a in all) fids.Add(a.FunctorId);
        fids.Sort();
        int n = 0;
        for (int i = 0; i < fids.Count; i++)
            if (n == 0 || fids[i] != fids[n - 1]) fids[n++] = fids[i];
        fids.RemoveRange(n, fids.Count - n);
        var fidArray = fids.ToArray();
        var reachedFid = new bool[fidArray.Length];
        var running = new HashSet<int>();
        var held = new List<object>();
        foreach (var activation in live())
        {
            activation.MarkReachedMarkers(fidArray, reachedFid);
            AddRunning(activation, running);
            activation.CollectIlChoicePointDelegates(held);
        }
        HashSet<CompiledPredicate>? sources = null;
        foreach (var a in all)
        {
            if (!reachedFid[System.Array.BinarySearch(fidArray, a.FunctorId)] && !a.ReachedBy(running, held))
                continue;
            sources ??= new HashSet<CompiledPredicate>(ReferenceEqualityComparer.Instance);
            foreach (var pred in a.Sources!.Values) sources.Add(pred);
        }
        return sources;
    }

    /// <summary>Releases every retired artifact no activation of the engine
    /// reaches: through a resume marker of its predicate, a compiled choice
    /// point of its code, or a method of its code on the stack.</summary>
    internal void ReleaseRetiredUnreached()
    {
        if (_retired.Count == 0 || _releasing > 0) return;
        _releasing++;
        try
        {
            var fids = new List<int>(_retired.Count);
            foreach (var a in _retired) fids.Add(a.FunctorId);
            fids.Sort();
            int n = 0;
            for (int i = 0; i < fids.Count; i++)
                if (n == 0 || fids[i] != fids[n - 1]) fids[n++] = fids[i];
            fids.RemoveRange(n, fids.Count - n);
            var fidArray = fids.ToArray();
            var reachedFid = new bool[fidArray.Length];
            var running = new HashSet<int>();
            var held = new List<object>();
            bool snapshots = false;
            foreach (var a in _retired) snapshots |= a.SnapshotSelfTail;
            if (LiveActivations is { } live)
                foreach (var activation in live())
                {
                    if (!snapshots)
                    {
                        activation.MarkReachedMarkers(fidArray, reachedFid);
                        AddRunning(activation, running);
                        activation.CollectIlChoicePointDelegates(held);
                        activation.StaleSnapshotReached = false;
                        continue;
                    }
                    // ADR-023: per activation, for the one that can still
                    // run an evicted snapshot.
                    var ownFid = new bool[fidArray.Length];
                    var ownRunning = new HashSet<int>();
                    var ownHeld = new List<object>();
                    activation.MarkReachedMarkers(fidArray, ownFid);
                    AddRunning(activation, ownRunning);
                    activation.CollectIlChoicePointDelegates(ownHeld);
                    bool stale = false;
                    foreach (var a in _retired)
                        if (a.SnapshotSelfTail
                            && (ownFid[System.Array.BinarySearch(fidArray, a.FunctorId)]
                                || ownRunning.Contains(-a.FunctorId) || a.ReachedBy(ownRunning, ownHeld)))
                        {
                            stale = true;
                            break;
                        }
                    activation.StaleSnapshotReached = stale;
                    for (int i = 0; i < ownFid.Length; i++) reachedFid[i] |= ownFid[i];
                    running.UnionWith(ownRunning);
                    held.AddRange(ownHeld);
                }
            int kept = 0;
            for (int i = 0; i < _retired.Count; i++)
            {
                var a = _retired[i];
                bool reached = reachedFid[System.Array.BinarySearch(fidArray, a.FunctorId)]
                    || a.ReachedBy(running, held);
                if (reached)
                {
                    _retired[kept++] = a;
                    continue;
                }
                if (a.Atoms.Length > 0) DropAtoms?.Invoke(a.Atoms);
                ReleasedArtifacts++;
            }
            _retired.RemoveRange(kept, _retired.Count - kept);
        }
        finally { _releasing--; }
    }

    // Installs compiled code for a functor, or parks it while the functor's
    // retired code can still be resumed into: a resume marker names the functor
    // and a cursor, not a version, so two versions never serve one functor.
    private bool InstallCompiled(int functorId, IlPredicateCompiler.PgoCompileResult result,
        CompiledPredicate target, CalleeRecorder? callees, bool isDynamic, int epoch, int stamp)
    {
        ReleaseRetiredUnreached();
        if (RetiredOf(functorId) is not null)
        {
            _deferred[functorId] = new DeferredInstall
            {
                Result = result, Target = target, Callees = callees, IsDynamic = isDynamic,
                Stamp = stamp, Epoch = epoch,
            };
            DeferredInstalls++;
            return false;
        }
        var del = isDynamic ? GuardDynamicSnapshot(functorId, result.Delegate) : result.Delegate;
        var artifact = ArtifactFor(functorId, result.Delegate, target, callees, result.Cps);
        artifact.SnapshotSelfTail = isDynamic && SelfTailIn(artifact);
        InstallDelegate(functorId, del, artifact);
        RecordCopies(functorId, callees);
        if (result.Cps is { } cps) _cpsCode[functorId] = cps;
        if (result.ProfileKey >= 0) _pgoProfileKeys[functorId] = result.ProfileKey;
        CalleeChanged?.Invoke(functorId);
        // A dynamic snapshot goes at its next mutation, and its aliases with it.
        if (!isDynamic) InstallMemberAliases(functorId, del, callees);
        return true;
    }

    // A call of a functor whose install waits: installed once the retired code
    // is gone, if the code still fits the program; else the counter warms it
    // again. The check walks the activations, so it runs on every 64th call.
    private PredicateDelegate? ServeDeferred(int functorId, DeferredInstall waiting)
    {
        DeferredCalls++;
        if (RetiredOf(functorId) is not null)
        {
            if ((++waiting.Calls & 63) != 0) return null;
            ReleaseRetiredUnreached();
            if (RetiredOf(functorId) is not null) return null;
        }
        _deferred.Remove(functorId);
        _mutationStamp.TryGetValue(functorId, out int stampNow);
        if (stampNow != waiting.Stamp || ChangedSince(waiting.Callees, waiting.Epoch)) return null;
        return InstallCompiled(functorId, waiting.Result, waiting.Target, waiting.Callees, waiting.IsDynamic,
                waiting.Epoch, waiting.Stamp)
            ? _delegates[functorId] : null;
    }
}
