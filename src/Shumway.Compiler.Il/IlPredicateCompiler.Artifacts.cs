using System.Reflection;
using System.Runtime.CompilerServices;
using Shumway.Core;

namespace Shumway.Compiler.Il;

/// <summary>
/// The code one compile emits at run time: its delegates, and the images its
/// methods load from their literal tables. The engine claims the atoms the code
/// names while any of it can run (ADR-003); a method stores the artifact's id in
/// its activation before calling a builtin that may change code, which is how a
/// method on the stack is known to be running.
/// </summary>
public sealed class IlArtifact
{
    private static int _nextId;

    private Delegate[] _delegates = System.Array.Empty<Delegate>();
    private TermImage[] _images = System.Array.Empty<TermImage>();
    private List<IlResumePoint>? _points;

    /// <summary>Process-wide, never 0: what a method stores as running.</summary>
    public int Id { get; } = Interlocked.Increment(ref _nextId);

    /// <summary>Whether its code tests the wake queue after a builtin (ADR-049,
    /// point 9); code compiled for the debugger has no wake points.</summary>
    public bool WakePoints { get; } = IlPredicateCompiler.WakePoints;

    /// <summary>ADR-023: whether its code is a dynamic predicate's snapshot
    /// that jumps to its own entry, past the guard of a new call.</summary>
    public bool SnapshotSelfTail { get; internal set; }

    /// <summary>The delegates the compile created, the continuation methods'
    /// among them.</summary>
    public IReadOnlyList<Delegate> Delegates => Volatile.Read(ref _delegates);

    /// <summary>The images the methods load by reference.</summary>
    public IReadOnlyList<TermImage> Images => Volatile.Read(ref _images);

    // Replaced, never changed: the continuation methods are added on the
    // worker while the engine's thread may read the artifact.
    internal void Add(Delegate del, IReadOnlyList<object> literals)
    {
        lock (this)
        {
            var delegates = new Delegate[_delegates.Length + 1];
            System.Array.Copy(_delegates, delegates, _delegates.Length);
            delegates[^1] = del;
            Volatile.Write(ref _delegates, delegates);
            List<TermImage>? added = null;
            foreach (object literal in literals)
                if (literal is TermImage image && System.Array.IndexOf(_images, image) < 0
                    && (added is null || !added.Contains(image)))
                    (added ??= new()).Add(image);
            if (added is null) return;
            var images = new TermImage[_images.Length + added.Count];
            System.Array.Copy(_images, images, _images.Length);
            added.CopyTo(images, _images.Length);
            Volatile.Write(ref _images, images);
        }
    }

    // ADR-049 (point 13): a cursor the compile's methods resume at, and the
    // point of the bytecode it stands for. A later emission of the same
    // cursor (a region planned again) replaces an earlier one.
    internal void AddPoint(IlResumePoint point)
    {
        lock (this) (_points ??= new()).Add(point);
    }

    /// <summary>The point of the bytecode that a resume of
    /// <paramref name="markerFid"/> at <paramref name="cursor"/> stands for.</summary>
    public bool TryGetPoint(int markerFid, int cursor, out IlResumePoint point)
    {
        lock (this)
        {
            if (_points is { } points)
                for (int i = points.Count - 1; i >= 0; i--)
                    if (points[i].MarkerFid == markerFid && points[i].Cursor == cursor)
                    {
                        point = points[i];
                        return true;
                    }
        }
        point = default;
        return false;
    }
}

/// <summary>What a resume cursor stands for in the bytecode a compile read
/// (ADR-049, point 13): the continuation of a call at <see cref="Pc"/> of
/// <see cref="CodeFid"/>'s bytecode, where Tier-0 holds what the method holds
/// (<see cref="Plain"/>), or a point inside a construct whose state the method
/// keeps apart. For a choice point's alternative (<see cref="Alt"/>), Pc is the
/// instruction a choice point of Tier-0 names there (point 14), and for the
/// alternative of a callee compiled inline, <see cref="RetPc"/> of
/// <see cref="RetFid"/>'s bytecode is the continuation of its call.</summary>
public readonly record struct IlResumePoint(int MarkerFid, int Cursor, int CodeFid, int Pc, bool Plain,
    bool Alt = false, int RetFid = 0, int RetPc = -1);

public sealed partial class IlPredicateCompiler
{
    // The artifact of the compile in progress on this thread; null in a
    // persisted emission, whose code claims nothing (a bundle's atoms are
    // permanent) and names no artifact.
    [ThreadStatic] private static IlArtifact? _artifact;

    private static readonly ConditionalWeakTable<Delegate, IlArtifact> _artifactByDelegate = new();
    private static readonly object _artifactLock = new();

    /// <summary>The artifact <paramref name="del"/> belongs to; null for a
    /// delegate no run-time compile created.</summary>
    public static IlArtifact? ArtifactOf(Delegate del)
        => _artifactByDelegate.TryGetValue(del, out var artifact) ? artifact : null;

    private static readonly FieldInfo IlArtifactField =
        typeof(Activation).GetField(nameof(Activation._ilArtifact))!;

    // A compile's artifact, opened at its entry: the outermost scope creates
    // it, or joins the one given (continuation methods join their delegate's).
    private readonly struct ArtifactScope : IDisposable
    {
        private readonly IlArtifact? _prev;

        // Declared: `new ArtifactScope()` binds to a struct's default
        // constructor, not to one whose parameter has a default.
        public ArtifactScope() : this(null) { }

        public ArtifactScope(IlArtifact? join)
        {
            _prev = _artifact;
            _artifact ??= join ?? new IlArtifact();
        }

        public void Dispose() => _artifact = _prev;
    }

    // A delegate the compile in progress created, with the literal table its
    // method reads.
    private static T NoteArtifactDelegate<T>(T del, IReadOnlyList<object> literals) where T : Delegate
    {
        if (_artifact is not { } artifact) return del;
        artifact.Add(del, literals);
        lock (_artifactLock)
            if (!_artifactByDelegate.TryGetValue(del, out _)) _artifactByDelegate.Add(del, artifact);
        return del;
    }

    // ADR-049 (point 13): the resume at cursor of markerFid continues at
    // pcAfter of the bytecode being emitted; plain when no inlined callee or
    // guard keeps state of its own there.
    private static void NoteResumePoint(int markerFid, int cursor, int pcAfter, int codeFid = 0,
        bool alt = false, int retFid = 0, int retPc = -1)
    {
        if (_artifact is not { } artifact)
        {
            if (_persistedSnapshot is { } snapshot && alt && _scope is null
                && markerFid == snapshot.FunctorId && (codeFid != 0 ? codeFid : CodeFid) == snapshot.FunctorId
                && snapshot.ClauseEnteredAt(pcAfter) is int clause and >= 0)
                (_persistedSnapshotAlternatives ??= new())[PartCursor(markerFid, cursor)] = clause;
            return;
        }
        // The cursor the marker carries: in a part, the head's form of it.
        artifact.AddPoint(new IlResumePoint(markerFid, PartCursor(markerFid, cursor),
            codeFid != 0 ? codeFid : CodeFid, pcAfter,
            Plain: _scope is null, Alt: alt, RetFid: retFid, RetPc: retPc));
    }

    // ADR-015, amendment of 2026-12-07: the dynamic predicate's snapshot a
    // persisted emission is emitting, and the clause each choice point of its
    // own tries, by cursor: a bundle keeps them, to move such a call to the
    // live chain when the predicate changes under arity_compat. A cursor
    // emitted again (a region planned again) names its last emission.
    [ThreadStatic] private static Shumway.Compiler.Wam.CompiledPredicate? _persistedSnapshot;
    [ThreadStatic] private static Dictionary<int, int>? _persistedSnapshotAlternatives;

    /// <summary>Starts collecting the choice points of <paramref name="predicate"/>
    /// when it is a dynamic predicate's snapshot; nothing for another.</summary>
    public static void BeginSnapshotAlternatives(Shumway.Compiler.Wam.CompiledPredicate predicate)
    {
        _persistedSnapshot = predicate.IsDynamicSnapshot ? predicate : null;
        _persistedSnapshotAlternatives = null;
    }

    /// <summary>The choice points collected since
    /// <see cref="BeginSnapshotAlternatives"/>, as pairs of a cursor and the
    /// place of the clause it tries; null for none.</summary>
    public static int[]? TakeSnapshotAlternatives()
    {
        var collected = _persistedSnapshotAlternatives;
        _persistedSnapshot = null;
        _persistedSnapshotAlternatives = null;
        if (collected is null) return null;
        var pairs = new int[2 * collected.Count];
        int i = 0;
        foreach (var (cursor, clause) in collected)
        {
            pairs[i++] = cursor;
            pairs[i++] = clause;
        }
        return pairs;
    }

    /// <summary>Before a call to a builtin that may change code: the method
    /// names its artifact as running, so the code stays claimed while the
    /// builtin runs and after it returns, until the dispatch loop regains
    /// control. Every other builtin call stores nothing.</summary>
    private static void EmitArtifactStore(IlEmit emit, int builtinId)
    {
        if (!Shumway.Builtins.BuiltinsRegistry.GetById(builtinId).MayChangeCode || !HasRunningName) return;
        emit.LoadArgument(0);
        EmitRunningName(emit);
        emit.StoreField(IlArtifactField);
    }

    /// <summary>A drain that comes back to the method: a woken goal may change
    /// code too, so the method names itself to it.</summary>
    private static void EmitWakeupFlush(IlEmit emit, IlLabel failLabel)
    {
        emit.LoadArgument(0);
        if (HasRunningName) EmitRunningName(emit);
        else emit.LoadConstant(0);
        EmitHelperCall(emit, EngineFlushWakeupsForIlCutMethod);
        emit.BranchIfFalse(failLabel);
    }

    private static bool HasRunningName => _persistPatches is not null ? CodeFid != 0 : _artifact is not null;

    /// <summary>What the method stores to say it is running. A bundle's code
    /// has no artifact when it is baked: it names its predicate, negated
    /// (ADR-049, point 17).</summary>
    private static void EmitRunningName(IlEmit emit)
    {
        if (_persistPatches is not null)
        {
            EmitFunctorId(emit, CodeFid);
            emit.Negate();
        }
        else
        {
            emit.LoadConstant(_artifact!.Id);
        }
    }
}
