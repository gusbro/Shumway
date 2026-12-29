using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public sealed partial class PrologEngine
{
    /// <summary>The bundle loader (extracted component) — see
    /// <see cref="BundleLoader"/>. Lazy so construction needs no ctor edit;
    /// the engine forwards the surface below.</summary>
    private BundleLoader? _bundleLoader;
    private BundleLoader Bundles => _bundleLoader ??= new BundleLoader(this);

    /// <summary>Loads a linked <c>.shum</c> bundle from disk into this engine.</summary>
    public void LoadBundle(string path)
    {
        LoadBundleFile(path);
        NoteHostBundle(null, _directory.FullPath(path));
    }

    internal void LoadBundleFile(string path) => Bundles.LoadBundle(_directory.Resolve(path));

    /// <summary>The bundles the host loaded: each with the directory it was
    /// in, or by its path alone. A full <see cref="RestoreState"/> drops the
    /// program and loads them again: a saved state holds the sources and the
    /// clauses, not a bundle's code.</summary>
    private readonly List<(Bundle? Bundle, string? Path, bool HasPrelude)> _hostBundles = new();
    private int _hostBundlesLoadedAt;
    private readonly HashSet<string> _hostBundleModules = new(StringComparer.Ordinal);

    private void NoteHostBundle(Bundle? bundle, string? path, bool bringsPrelude = false)
    {
        // A bundle loaded where there was a prelude does not bring its own.
        _hostBundles.Add((bundle, path, bringsPrelude));
        _hostBundleModules.UnionWith(Bundles.LastLoadedModules);
        _hostBundlesLoadedAt = IlPromotion.StaticEpoch;
    }

    /// <summary>Loads an in-memory <see cref="Bundle"/> into this engine.</summary>
    public void LoadBundle(Bundle bundle)
    {
        Bundles.LoadBundle(bundle);
        NoteHostBundle(bundle, null);
    }

    /// <summary>Loads an in-memory <see cref="Bundle"/> into this engine
    /// without running the <c>initialization/1</c> goals of its modules: for a
    /// tool that compiles the bundle's code. They run where the bundle loads,
    /// never where it is built.</summary>
    public void LoadBundleWithoutInitialization(Bundle bundle)
    {
        Bundles.LoadBundleCore(bundle, bundleDir: null, deferredInitialization: new());
        NoteHostBundle(bundle, null);
    }

    /// <summary>Loads the libraries the members of a librarian archive import
    /// and the archive does not hold, as loading it does first (ADR-038 §4),
    /// without loading the archive. A host that needs to tell the archive's own
    /// predicates from its dependencies' loads these before it.</summary>
    public void LoadLibraryDependencies(Bundle bundle) => Bundles.LoadLibraryDependencies(bundle);

    internal void LoadBundleCore(Bundle bundle, string? bundleDir,
        List<(Term Goal, string Module)>? deferredInitialization = null)
        => Bundles.LoadBundleCore(bundle, bundleDir, deferredInitialization);

    /// <summary>Arity <c>save/0,1</c> — snapshots consult history + dynamic
    /// clauses to a bundle file.</summary>
    public void SaveState(string path, bool dynamicOnly = false)
        => Bundles.SaveState(_directory.Resolve(path), dynamicOnly);

    public byte[] SaveStateToBytes(bool dynamicOnly = false)
        => Bundles.SaveStateToBytes(dynamicOnly);

    public void RestoreState(string path) => Bundles.RestoreState(_directory.Resolve(path));

    public void RestoreStateFromBytes(byte[] data) => Bundles.RestoreStateFromBytes(data);

    /// <summary>Test hook — true when the last static link came from the
    /// process-wide shared cache instead of a fresh link.</summary>
    internal bool LastStaticLinkWasSharedHit
    {
        get => Bundles.LastStaticLinkWasSharedHit;
        set => Bundles.LastStaticLinkWasSharedHit = value;
    }

    /// <summary>Test hook — process-wide count of real persisted-IL assembly
    /// loads (cache hits do not count).</summary>
    internal static int PersistedIlLoadCount => BundleLoader.PersistedIlLoadCount;

    internal static bool IsPersistedIlCached(BundleEntry entry)
        => BundleLoader.IsPersistedIlCached(entry);

    internal Shumway.Compiler.Wam.Linker.LinkResult GetOrLinkStatic(
        List<Shumway.Compiler.Wam.CompiledPredicate> staticPreds, int loadOffset)
        => Bundles.GetOrLinkStatic(staticPreds, loadOffset);

    /// <summary>Setups that walked the call sites of the whole program. For tests.</summary>
    internal long CallSiteWalks;

    internal void ForgetCallSitesOf(Shumway.Compiler.Wam.CompiledPredicate pred, int addr)
        => _bundleLoader?.ForgetCallSitesOf(pred, addr);

    internal List<(int Callee, int At, bool IsExecute)> RecordedCallSites()
        => _bundleLoader?.RecordedCallSites() ?? new();

    internal List<(int Fid, System.Reflection.MethodInfo Runs, Delegate? Code)> CompiledCodeSlots()
        => _bundleLoader?.CompiledCodeSlots() ?? new();

    internal void CallSitesMoved(byte[] from, byte[] to) => _bundleLoader?.CallSitesMoved(from, to);

    // The call sites recorded in the code new calls of fid ran until now.
    // Its version's, at the version's address: an entry loaded again holds
    // only the jump.
    private void ForgetCallSitesOf(Activation engine, int fid)
    {
        if (_bundleLoader is { } loader && EngineOwnsHostBuffer(engine)
            && GetOrCreateChainTable(engine).Versions is { } versions && versions.TryGetValue(fid, out var version))
            loader.ForgetCallSitesOf(version.Pred, version.Start);
    }

    internal void InstallCallIlRewrites(
        Shumway.Interpreter.BytecodeInterpreter interp,
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> predicatesByAddress,
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> queryPredicatesByAddress,
        int queryStart, int queryEnd)
        => Bundles.InstallCallIlRewrites(
            interp, predicatesByAddress, queryPredicatesByAddress, queryStart, queryEnd);
}
