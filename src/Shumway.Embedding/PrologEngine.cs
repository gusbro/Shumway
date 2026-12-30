using System.Collections.Immutable;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Lexer;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Interpreter;

namespace Shumway.Embedding;

/// <summary>
/// High-level entry point for embedding Shumway in a .NET host. Accumulates
/// consulted Prolog source into a set of named modules, then satisfies queries
/// by compiling every module's clauses with module-aware functor mangling,
/// linking, and running the result through the interpreter.
///
/// <para>The default module is <c>user</c>: source without an explicit
/// <c>:- module(name).</c> directive is appended there. An explicit
/// <c>:- module(name).</c> at the top of a consult creates / replaces the
/// named module — re-consulting the same module overwrites the previous
/// contents, matching ADR-008.</para>
/// </summary>
public sealed partial class PrologEngine : Shumway.Builtins.IGlobalVarHost, Shumway.Builtins.IFlagHost, Shumway.Builtins.IDialectAwareHost, Shumway.Builtins.IRandomHost, Shumway.Builtins.IQuotedAtomHost,
    Shumway.Core.IModuleNames, Shumway.Core.IDebuggableCode
{
    public const string DefaultModuleName = "user";

    /// <summary>Whether <paramref name="name"/> is a known library dialect
    /// (ADR-040) — so a CLI can tell a <c>dialect:path</c> library-dir spec
    /// from a plain Windows path before resolving it.</summary>
    public static bool IsKnownLibraryDialect(string name) =>
        DialectRegistry.IsKnownDialect(name);

    /// <summary>Shumway's version. The single source: the
    /// <c>version_data</c> Prolog flag (<c>shumway(Major, Minor, Patch,
    /// Build)</c>), the top-level banner and the assembly stamp all derive from
    /// these three numbers, so they can never disagree.</summary>
    public const int VersionMajor = 0;
    public const int VersionMinor = 9;
    public const int VersionPatch = 4;

    /// <summary>The version as <c>Major.Minor.Patch</c>.</summary>
    public static string VersionString =>
        $"{VersionMajor}.{VersionMinor}.{VersionPatch}";

    /// <summary>The top-level greeting — <c>Shumway Prolog 0.9.4 (64
    /// bits)</c>, in the shape GNU Prolog's banner uses. The bitness is the
    /// PROCESS's, not the machine's: a 32-bit .NET Framework host says
    /// <c>32 bits</c>, which is what a caller sizing a program to the address
    /// space needs to know (see the memory knees in ADR-043).</summary>
    public static string VersionBanner =>
        $"Shumway Prolog {VersionString} "
        + $"({(Environment.Is64BitProcess ? 64 : 32)} bits)";

    /// <summary>What the <c>version_data</c> flag's fourth argument lists, as
    /// name-value pairs: <c>git</c>, the short hash of the commit the engine
    /// was built from (left out for a build outside a git checkout);
    /// <c>runtime</c>, the version of the .NET runtime running it, which a
    /// framework-dependent build takes from the machine; <c>arch</c>, the
    /// process's architecture (<c>x64</c>, <c>x86</c>, <c>arm64</c>,
    /// <c>wasm</c> in the browser).</summary>
    public static IReadOnlyList<(string Name, string Value)> BuildInfo => _buildInfo ??= ReadBuildInfo();
    private static IReadOnlyList<(string Name, string Value)>? _buildInfo;

    private static IReadOnlyList<(string Name, string Value)> ReadBuildInfo()
    {
        var info = new List<(string, string)>(3);
        // The SDK stamps "<version>+<commit>" when the build ran in a git checkout.
        string? stamp = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(PrologEngine).Assembly)
            ?.InformationalVersion;
        if (GitShortHash(stamp) is { } hash) info.Add(("git", hash));
        info.Add(("runtime", RuntimeVersion(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription)));
        info.Add(("arch", ArchName(System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture)));
        return info;
    }

    /// <summary>The first seven hex digits after the <c>+</c> of an
    /// informational version; null when there is no commit in it.</summary>
    internal static string? GitShortHash(string? informationalVersion)
    {
        int plus = informationalVersion?.IndexOf('+') ?? -1;
        if (plus < 0 || informationalVersion!.Length < plus + 1 + 7) return null;
        string hash = informationalVersion.Substring(plus + 1, 7);
        foreach (char c in hash)
            if (!Uri.IsHexDigit(c)) return null;
        return hash.ToLowerInvariant();
    }

    /// <summary>The version in a runtime's description, its last word:
    /// <c>.NET 10.0.15</c> gives <c>10.0.15</c>, <c>.NET Framework
    /// 4.8.9221.0</c> gives <c>4.8.9221.0</c> (where <c>Environment.Version</c>
    /// says 4.0.30319.42000 for every 4.x).</summary>
    internal static string RuntimeVersion(string frameworkDescription)
    {
        string d = frameworkDescription.Trim();
        int space = d.LastIndexOf(' ');
        return space < 0 ? d : d.Substring(space + 1);
    }

    internal static string ArchName(System.Runtime.InteropServices.Architecture architecture)
        => architecture.ToString().ToLowerInvariant();

    /// <summary>Per-engine global-variable store backing
    /// the SWI <c>nb_setval/2</c> / <c>nb_getval/2</c> family.
    /// Survives across queries on this engine.</summary>
    /// <summary>The image a non-backtrackable global keeps: a solution buffer of
    /// one, for the reason findall/3 keeps its solutions in one -- the value has
    /// to outlive the heap it came from.</summary>
    object Shumway.Builtins.IGlobalVarHost.SnapshotValue(
        Shumway.Core.Activation engine, int registerIndex)
    {
        var value = new SolutionBuffer();
        value.Add(engine, engine.GetRegister(registerIndex));
        return value;
    }

    Shumway.Core.Cell Shumway.Builtins.IGlobalVarHost.EmitValue(
        Shumway.Core.Activation engine, object payload)
        => ((SolutionBuffer)payload).Emit(engine, 0);

    public Shumway.Builtins.GlobalVarStore GlobalVars { get; } =
        new Shumway.Builtins.GlobalVarStore();

    // statistics/2 support: a wall-clock reference taken at engine creation,
    // plus the last-observed totals so the classic
    // `statistics(runtime, _), Work, statistics(runtime, [_, Delta])` idiom
    // reports the elapsed time between two calls.
    private readonly long _statsWallStart = System.Diagnostics.Stopwatch.GetTimestamp();
    private readonly System.Collections.Generic.Dictionary<string, long> _statsLast = new();

    /// <summary>Wall-clock milliseconds since this engine was created.</summary>
    internal long StatsWalltimeMs() =>
        (System.Diagnostics.Stopwatch.GetTimestamp() - _statsWallStart) * 1000L
            / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>The clock of the CPU series when the host keeps one: the
    /// time the engine works. The web host sets it (ADR-068). Null: the
    /// process's CPU time.</summary>
    internal WorkMeter? WorkClock { get; set; }

    // The browser keeps no CPU time: its getrusage answers 1 s user and 2 s
    // system, always. Without a host clock there, the time since the first
    // engine stands for it.
    private static readonly long s_firstEngineStart = System.Diagnostics.Stopwatch.GetTimestamp();

    private static long ElapsedSinceFirstEngineMs() =>
        (System.Diagnostics.Stopwatch.GetTimestamp() - s_firstEngineStart) * 1000L
            / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>CPU milliseconds (user + kernel) so far: the <c>runtime</c>
    /// series. Process-wide, but for a single-threaded benchmark loop it
    /// tracks the engine's own compute.</summary>
    internal long StatsRuntimeMs()
    {
        if (WorkClock is { } clock) return clock.TotalMs();
#if NETFRAMEWORK
        // Environment.CpuUsage is .NET 8+; the Process property is the same
        // number fetched the pre-8 way.
        return (long)System.Diagnostics.Process.GetCurrentProcess()
            .TotalProcessorTime.TotalMilliseconds;
#else
        if (OperatingSystem.IsBrowser()) return ElapsedSinceFirstEngineMs();
        return (long)System.Environment.CpuUsage.TotalTime.TotalMilliseconds;
#endif
    }

    /// <summary>CPU milliseconds spent in user code: the GNU
    /// <c>user_time</c> series, which is the same clock split. A host clock
    /// and the browser count it all as user time.</summary>
    internal long StatsUserTimeMs()
    {
        if (WorkClock is { } clock) return clock.TotalMs();
#if NETFRAMEWORK
        return (long)System.Diagnostics.Process.GetCurrentProcess()
            .UserProcessorTime.TotalMilliseconds;
#else
        if (OperatingSystem.IsBrowser()) return ElapsedSinceFirstEngineMs();
        return (long)System.Environment.CpuUsage.UserTime.TotalMilliseconds;
#endif
    }

    /// <summary>CPU milliseconds spent in the kernel on this process's
    /// behalf: the GNU <c>system_time</c> series. Zero under a host clock
    /// and in the browser.</summary>
    internal long StatsSystemTimeMs()
    {
        if (WorkClock is not null) return 0;
#if NETFRAMEWORK
        return (long)System.Diagnostics.Process.GetCurrentProcess()
            .PrivilegedProcessorTime.TotalMilliseconds;
#else
        if (OperatingSystem.IsBrowser()) return 0;
        return (long)System.Environment.CpuUsage.PrivilegedTime.TotalMilliseconds;
#endif
    }

    /// <summary>The delta for one statistics key since the previous call with
    /// that key, updating the reference.</summary>
    internal long StatsTakeDelta(string key, long total)
    {
        _statsLast.TryGetValue(key, out long previous);
        _statsLast[key] = total;
        return total - previous;
    }

    /// <summary>Per-engine <c>flag/3</c> store (SWI). A global,
    /// non-backtrackable key → value map, distinct from
    /// <see cref="GlobalVars"/>. Survives across queries — a flag counter
    /// persists through a failure-driven loop (library(gensym)).</summary>
    public Shumway.Builtins.FlagStore FlagStore { get; } =
        new Shumway.Builtins.FlagStore();

    internal readonly Dictionary<string, ModuleManifest> _modules = new()
    {
        [DefaultModuleName] = new ModuleManifest(DefaultModuleName),
    };
    // Lazily-built set of every static head functor across all modules.
    // Backs the static branch of HasPredicate / AllStaticAndDynamicFunctors
    // so those are O(1) instead of a full clause scan — predicate_property/2
    // (which Logtalk's compiler calls per goal) was O(clauses × calls) without
    // it. Nulled at every static-clause mutation (consult / restore / bundle
    // load); dynamic functors are checked live against _dynStore.Functors, so
    // assert/retract need not invalidate it.
    internal HashSet<int>? _staticHeadFunctorsCache;
    // Built by the same scan, invalidated with it: the head functors a
    // grammar rule defines (predicate_property(H, non_terminal)).
    internal HashSet<int>? _nonTerminalFunctorsCache;
    // Built by the same scan, invalidated with it: the head functors of the
    // global namespace, which an export-qualified module adds nothing to.
    internal HashSet<int>? _globalStaticHeadFunctorsCache;
    // The static clauses by the head functor they define, for clause/2:
    // dropped with _staticHeadFunctorsCache (DropStaticClauseCaches), extended
    // by a load that only adds (StaticClausesAppended).
    internal StaticClausesByHead? _staticClausesByHead;
    // Set for the duration of a runtime consult (consult/1 called from within a
    // live query). When set, source-declared dynamic clauses are also pushed
    // into the live dispatch (AppendDynamicClauseIncremental) so a call later in
    // the same query sees them — exactly as a runtime assertz would. Null during
    // startup/ctor consults, where the next query builds dispatch fresh.
    internal Activation? _liveConsultEngine;
    /// <summary>How the goal a live consult is running ended, reported by
    /// <c>'$consult_goal_outcome'/1</c>: null while it runs and when it
    /// succeeded, else <c>failed</c> or <c>raised(Ball)</c>.</summary>
    internal Term? ConsultGoalOutcome;
    /// <summary>Compiled-program products built so far: one per query setup
    /// that found the program changed. A load's setup cost grows with it, and
    /// the tests that pin which mutations leave the product in place read it.</summary>
    internal long ProgramProductBuilds;
    internal readonly OperatorTable _operators = OperatorTable.Default();

    /// <summary>ADR-046 — per-module operator layers, each parented by
    /// <see cref="_operators"/> (the <c>user</c> table). Created on demand;
    /// a module that never declares an operator has no entry and reads
    /// straight from the user table (zero-cost common case). Distinct from
    /// <c>_moduleOperators</c> (the flat attribution list separate
    /// compilation persists).</summary>
    internal readonly Dictionary<string, OperatorTable> _moduleOpLayers = new();

    /// <summary>ADR-046 — the operators each module exports (the
    /// <c>op(P,T,N)</c> terms of its export list). Applied to the
    /// importer's layer by <c>use_module</c>.</summary>
    internal readonly Dictionary<string,
        List<(int Precedence, OperatorType Type, string Name)>> _moduleExportedOps = new();

    /// <summary>The operator layer used to read module
    /// <paramref name="module"/>'s text: its own layer over the user
    /// table, or the user table itself for bare/user text.</summary>
    internal OperatorTable ModuleOperatorLayer(string module)
    {
        if (module == DefaultModuleName) return _operators;
        if (!_moduleOpLayers.TryGetValue(module, out var t))
        {
            _moduleOpLayers[module] = t = new OperatorTable(_operators);
            // The separate-compilation attribution (module -> its op defs,
            // persisted into the .shmo) listens on the user table; a layer
            // define must feed the same collector. Read through at fire
            // time — the collector delegate is (re)wired per consult.
            t.OnDefine = (n, prec, ty) => _operators.OnDefine?.Invoke(n, prec, ty);
        }
        return t;
    }

    /// <summary>ADR-046 — applies the operators exported by
    /// <paramref name="sourceModule"/> to <paramref name="target"/> (the
    /// importer's layer, or the user table for a top-level import).</summary>
    internal void ApplyExportedOperators(string sourceModule, OperatorTable target)
    {
        if (!_moduleExportedOps.TryGetValue(sourceModule, out var ops)) return;
        foreach (var (prec, type, opName) in ops)
            target.Define(opName, prec, type);
    }

    /// <summary>Every source loaded, in order, but the prelude and the
    /// engine's libraries: what <see cref="SaveState"/> writes and
    /// <see cref="RestoreState"/> loads again.</summary>
    internal readonly List<SavedSource> _consultHistory = new();

    /// <summary>Full paths already consulted — a re-consult of a loaded file
    /// is a no-op instead of doubling its clauses.</summary>
    internal readonly HashSet<string> _consultedPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What each loaded file looked like when it was loaded, so that
    /// "already loaded" can mean "already loaded, and unchanged".
    ///
    /// <para><c>use_module</c> is idempotent by design — importing a library
    /// twice must not consult it twice. But someone editing the file they just
    /// imported means the opposite by the same act: reloading the importer has
    /// to pick the change up, or the program runs against a version that is no
    /// longer on disk. Both are true, and the file itself says which applies.</para></summary>
    private readonly Dictionary<string, (DateTime Written, long Size)> _loadStamps
        = new(StringComparer.OrdinalIgnoreCase);

    private static (DateTime Written, long Size) StampOf(string fullPath)
    {
        try
        {
            var info = new System.IO.FileInfo(fullPath);
            return (info.LastWriteTimeUtc, info.Length);
        }
        catch { return (default, -1); }
    }

    /// <summary>Records a file as loaded, as it is now.</summary>
    internal void NoteFileLoaded(string path)
    {
        try
        {
            string full = _directory.FullPath(path);
            _consultedPaths.Add(full);
            _loadStamps[full] = StampOf(full);
        }
        catch { /* unresolvable path — idempotency simply won't apply */ }
    }

    /// <summary>The text loaded for <paramref name="fullPath"/> was not read
    /// from the disk: a file there now with another one differs from it.</summary>
    internal void NoteFileMayDiffer(string fullPath)
    {
        if (!_loadStamps.ContainsKey(fullPath) || !System.IO.File.Exists(fullPath)) return;
        string? loaded = null;
        foreach (var source in _consultHistory)
            if (string.Equals(source.Path, fullPath, StringComparison.OrdinalIgnoreCase))
                loaded = source.Text;
        try
        {
            if (loaded == TextFile.ReadAllText(fullPath, _flags.DefaultTextEncoding)) return;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        _loadStamps[fullPath] = (default, -2);
    }

    /// <summary>Whether <paramref name="fullPath"/> differs from what was loaded.
    ///
    /// <para>No stamp means not changed — this only ever forces a reload of
    /// something we know has moved. A file loaded by a route that records no
    /// stamp (a <c>.shum</c> bundle, whose load returns before the source path
    /// is noted) would otherwise look changed forever and be re-loaded on every
    /// import, undoing the idempotence this sits inside.</para></summary>
    internal bool FileDiffersFromLoad(string fullPath)
        => _loadStamps.TryGetValue(fullPath, out var loaded) && StampOf(fullPath) != loaded;

    /// <summary>Whether a source file is already loaded and unchanged since —
    /// i.e. whether <c>ensure_loaded/1</c> has nothing left to do. Changed on
    /// disk counts as not-loaded, the same reading <c>use_module</c> takes:
    /// someone is editing it, and a program running against a version that no
    /// longer exists is the worse outcome.</summary>
    /// <summary>Whether this path has been loaded at all, regardless of
    /// whether it has changed since.</summary>
    internal bool WasConsulted(string path)
    {
        try { return _consultedPaths.Contains(_directory.FullPath(path)); }
        catch { return false; }
    }

    internal bool IsLoadedAndUnchanged(string path)
    {
        string full;
        try { full = _directory.FullPath(path); }
        catch { return false; }
        return _consultedPaths.Contains(full) && !FileDiffersFromLoad(full);
    }

    /// <summary>ADR-035 — functors whose module was declared :- disable_debug.
    /// Engine-wide (fids are global) and additive across consults.</summary>
    internal readonly HashSet<int> _nonDebuggableFunctors = new();
    internal readonly HashSet<string> _nonDebuggableModules = new();

    /// <summary>ADR-035 — the DebugSiteTable file id the consult in progress
    /// is reading (default: the synthetic string-source file).</summary>
    internal int _debugFileId = Shumway.Core.DebugSiteTable.InternFile("<string>");

    /// <summary>Directory of the file being consulted (null for a raw string
    /// consult) — :- include/1 paths resolve against it.</summary>
    internal string? _consultBaseDir;

    /// <summary>The module + file currently being loaded, for
    /// <c>prolog_load_context/2</c> (SWI/Scryer) — a term_expansion/goal_expansion
    /// hook reads the current module through it rather than an extra hook argument.
    /// Set (and saved/restored for nested consults) around each consult; null
    /// outside a consult.</summary>
    internal string? _currentLoadModule;
    internal string? _currentLoadFile;

    /// <summary>Module name → the full path of the <c>.pl</c> it was consulted
    /// from, or <c>null</c> when it was loaded from an embedded source string
    /// (a baked-in library / shim / prelude / a raw <c>ConsultString</c>). Fed
    /// from <see cref="_currentLoadFile"/> at module registration; used by the
    /// separate-compilation tool to date a module's <c>.shmo</c> against its
    /// source for incremental rebuilds.</summary>
    internal readonly Dictionary<string, string?> _moduleSourceFile = new();

    /// <summary>The text of a source a rebuild (ADR-076) or a restored state
    /// holds in memory, by its full path: loading that path reads this text,
    /// and nothing is written to disk for it.</summary>
    internal IReadOnlyDictionary<string, string>? _sourcesInMemory;

    internal string? SourceInMemory(string fullPath)
        => _sourcesInMemory is { } held && held.TryGetValue(fullPath, out string? text) ? text : null;

    /// <summary>As <see cref="SourceFileExists"/>, for a file a program names:
    /// one it may not read is not there for it.</summary>
    internal bool ProgramFileExists(string path) => _directory.MayRead(path) && SourceFileExists(path);

    /// <summary>Whether a source can be loaded from <paramref name="path"/>.</summary>
    internal bool SourceFileExists(string path)
    {
        if (System.IO.File.Exists(path)) return true;
        if (_sourcesInMemory is null) return false;
        try { return SourceInMemory(_directory.FullPath(path)) is not null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.PathTooLongException)
        { return false; }
    }

    /// <summary>The source file a module was consulted from, or <c>null</c> if
    /// it came from an embedded string (baked-in library, prelude, shim).</summary>
    internal string? ModuleSourceFile(string moduleName) =>
        _moduleSourceFile.TryGetValue(moduleName, out var f) ? f : null;

    /// <summary>ADR-038 §4: the modules that bundle loads brought in. They are
    /// their bundle's code, so compiling a library emits no object for them.</summary>
    internal readonly HashSet<string> _modulesFromBundles = new(StringComparer.Ordinal);

    /// <summary>ADR-056, amendment: the modules without a module directive that
    /// a library's bundle brought (use_module, ensure_loaded), in load order.
    /// Their predicates are user's, as the library's source defines them.</summary>
    internal readonly List<string> _bareLibraryModules = new();

    /// <summary>Loads of a library from its bundle in progress.</summary>
    internal int _libraryBundleLoadDepth;

    /// <summary>Where a bundle load inside a running goal puts the bundle's
    /// initialization goals, to run once its code is linked into the goal
    /// (<see cref="LoadBundleLinkingLive"/>); null otherwise.</summary>
    internal List<(Shumway.Compiler.Ast.Term Goal, string Module)>? _deferredBundleInitialization;

    /// <summary>ADR-038 §4: the dynamic clauses that bundle loads seeded, kept
    /// only by an engine that compiles a library (null elsewhere): its object
    /// seeds what its own load added, never what a bundle did.</summary>
    internal HashSet<Shumway.Compiler.Ast.Clause>? _clausesFromBundles;

    /// <summary>Dynamic functor id → the module whose consult declared it
    /// <c>:- dynamic</c>. The dynamic store itself is engine-wide (flat
    /// global), but separate compilation needs to seed each dynamic
    /// predicate's clauses from its declaring module's <c>.shmo</c> exactly
    /// once — so each object is self-contained and no shared dependency is
    /// double-seeded.</summary>
    internal readonly Dictionary<int, string> _dynamicDeclaringModule = new();

    /// <summary>Meta-predicate templates from <c>:- meta_predicate(Spec)</c>
    /// directives, keyed by the template's functor id as written (the bare
    /// public name — which is what a <c>predicate_property/2</c> query
    /// resolves). Surfaced as the <c>meta_predicate(Template)</c> property;
    /// Logtalk's compiler reads it there to know a goal argument must be
    /// wrapped for the calling context.</summary>
    internal readonly Dictionary<int, Term> _metaPredicateTemplates = new();

    /// <summary>Whether the recorded <c>meta_predicate</c> template describes
    /// the predicate: not the prelude's, for a predicate an arity program
    /// replaced.</summary>
    internal bool MetaTemplateDescribes(int fid)
        => !_replacedPreludeFunctors.Contains(fid) || DeclaredMetaOutsidePrelude(fid);

    private bool DeclaredMetaOutsidePrelude(int fid)
    {
        if (!_metaPredicateDeclarers.TryGetValue(fid, out var declarers)) return false;
        foreach (string module in declarers)
            if (module != Prelude.ModuleName) return true;
        return false;
    }

    /// <summary>ADR-056: the meta-argument positions of the predicate a call
    /// resolves to, by its bare functor id. <paramref name="localModule"/>
    /// names the calling module when the call resolves to that module's own
    /// predicate: then only that module's own <c>meta_predicate</c>
    /// declaration counts, since a program's <c>partition/4</c> is not the
    /// prelude's. Otherwise the declared template, else the prelude's
    /// undeclared higher-order predicates. Null for a predicate with
    /// none.</summary>
    internal int[]? MetaArgSpec(int fid, string? localModule)
    {
        _metaPredicateTemplates.TryGetValue(fid, out Term? template);
        var key = (fid, localModule);
        if (_metaArgSpecCache.TryGetValue(key, out var cached)
            && ReferenceEquals(cached.Template, template))
            return cached.Spec;
        int[]? spec;
        // A `:` argument of the system's own predicate, a builtin or the
        // prelude's, stays bare where bare names the global store.
        bool system = Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _)
            || _preludeFunctors.Contains(fid)
            || (_metaPredicateDeclarers.TryGetValue(fid, out var declaredBy)
                && declaredBy.Contains(Prelude.ModuleName));
        if (localModule is not null)
            spec = template is not null
                   && _metaPredicateDeclarers.TryGetValue(fid, out var declarers)
                   && declarers.Contains(localModule)
                ? ModuleRewrite.MetaArgSpecOfTemplate(template, system)
                : null;
        // A predicate an arity program replaced is described by a program's
        // declaration, never by the one the prelude made for its own.
        else if (_replacedPreludeFunctors.Contains(fid) && !DeclaredMetaOutsidePrelude(fid)) spec = null;
        else spec = template is not null ? ModuleRewrite.MetaArgSpecOfTemplate(template, system) : null;
        _metaArgSpecCache[key] = (template, spec);
        return spec;
    }

    /// <summary>The modules whose consult declared a
    /// <c>meta_predicate</c> template, by functor id.</summary>
    internal readonly Dictionary<int, HashSet<string>> _metaPredicateDeclarers = new();

    /// <summary>The templates <paramref name="module"/> declared.</summary>
    internal List<Term> MetaTemplatesOf(string module)
    {
        var templates = new List<Term>();
        foreach (var (fid, declarers) in _metaPredicateDeclarers)
            if (declarers.Contains(module) && _metaPredicateTemplates.TryGetValue(fid, out Term? t))
                templates.Add(t);
        return templates;
    }

    /// <summary>A bundle's module declared <paramref name="templates"/>, as
    /// the consult of its directives records them.</summary>
    internal void RecordMetaTemplates(string module, IReadOnlyList<Term> templates)
    {
        foreach (Term t in templates)
        {
            if (t is not CompoundTerm c) continue;
            int fid = FunctorTable.Intern(AtomTable.Intern(c.Functor, permanent: true).Id, c.Args.Length);
            _metaPredicateTemplates[fid] = t;
            if (!_metaPredicateDeclarers.TryGetValue(fid, out var declarers))
                _metaPredicateDeclarers[fid] = declarers = new HashSet<string>();
            declarers.Add(module);
        }
    }

    // An entry answers only while the template it was computed from is still
    // the declared one.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int, string?), (Term? Template, int[]? Spec)>
        _metaArgSpecCache = new();

    /// <summary>ADR-055: the clauses a source defined for another module
    /// (<c>M:Head :- Body</c>), by source (its module for a module file, its
    /// file or string buffer otherwise) and target module. A reload withdraws
    /// its source's entries; a module replaced by its own reload keeps the
    /// entries other sources gave it.</summary>
    internal readonly List<(string Source, string Target, Clause Clause)> _foreignClauses = new();

    /// <summary>The clauses each source gave its multifile predicates, keyed as
    /// <see cref="_foreignClauses"/> is. <c>:- multifile</c> makes a predicate
    /// dynamic, so they all sit in the dynamic store; a reload of the source
    /// withdraws its own and leaves the other sources' and the asserted ones.</summary>
    internal readonly Dictionary<string, List<(int Fid, Clause Clause)>> _multifileClauses =
        new(StringComparer.Ordinal);

    /// <summary>The control constructs' meta-templates. They are not
    /// predicates, so no <c>:- meta_predicate</c> directive can name them
    /// (`','(0,0)` in a directive reads as the conjunction-of-specs form),
    /// but predicate_property/2 must still report their goal arguments —
    /// Logtalk's compiler reads exactly this to decide what to wrap.</summary>
    private void SeedControlMetaTemplates()
    {
        foreach (string ctl in new[] { ",", ";", "->", "*->" })
        {
            int fid = FunctorTable.Intern(AtomTable.Intern(ctl, permanent: true).Id, 2);
            _metaPredicateTemplates[fid] = new CompoundTerm(ctl,
                new Term[] { new IntTerm(0), new IntTerm(0) });
        }
    }

    /// <summary>Records the <c>:- meta_predicate</c> templates of a baked
    /// source without consulting it — a bundle (the prelude of every --exe
    /// and of WebShumway's stdlib, the engine's own libraries) installs
    /// bytecode and executes no directives, so the <c>meta_predicate(T)</c>
    /// property would silently vanish there while the live engine reports
    /// it (Logtalk's compiler decides wrapping from exactly this property).
    /// The directives are one-per-line in the source; scanning them costs
    /// nothing next to the full parse the bake exists to avoid. Parsed with
    /// the default operator table, like the source's own consult.</summary>
    internal void SeedMetaTemplatesFromSource(string source)
    {
        foreach (System.Text.RegularExpressions.Match m in
            System.Text.RegularExpressions.Regex.Matches(source,
                @"^\s*:-\s*meta_predicate\((.*)\)\s*\.\s*$",
                System.Text.RegularExpressions.RegexOptions.Multiline))
        {
            try
            {
                var parser = new Shumway.Compiler.Parsing.Parser(
                    new Shumway.Compiler.Lexer.Lexer(m.Groups[1].Value),
                    Shumway.Compiler.Parsing.OperatorTable.Default());
                RecordMetaTemplateSpec(parser.ReadTerm());
            }
            catch (Exception ex) when (
                ex is Shumway.Compiler.Parsing.ParseException
                    or Shumway.Compiler.Lexer.LexerException)
            {
                // advisory, like the consult-time directive
            }
        }
    }

    /// <summary>The same walk ConsultPipeline's directive handler does: a
    /// single template, a <c>','</c>-conjunction, or <c>Module:Template</c>
    /// (stored under the bare name).</summary>
    private void RecordMetaTemplateSpec(Term spec)
    {
        switch (spec)
        {
            case CompoundTerm { Functor: ",", Args.Length: 2 } conj:
                RecordMetaTemplateSpec(conj.Args[0]);
                RecordMetaTemplateSpec(conj.Args[1]);
                break;
            case CompoundTerm { Functor: ":", Args.Length: 2 } qual:
                RecordMetaTemplateSpec(qual.Args[1]);
                break;
            case CompoundTerm template:
                _metaPredicateTemplates[FunctorTable.Intern(
                    AtomTable.Intern(template.Functor, permanent: true).Id,
                    template.Args.Length)] = template;
                break;
        }
    }

    /// <summary>The module that declared a dynamic functor <c>:- dynamic</c>,
    /// or <c>null</c> if it was auto-promoted (implicit_dynamic) with no
    /// declaration.</summary>
    internal string? DynamicDeclaringModule(int functorId) =>
        _dynamicDeclaringModule.TryGetValue(functorId, out var m) ? m : null;

    /// <summary>The clause index the in-file term_expansion re-expansion pass is
    /// currently expanding, or -1 outside that pass. An in-file hook's clause is
    /// committed guarded by <c>'$te_after'(HookIndex)</c>, which succeeds when this
    /// is -1 (any later consult — the hook always applies then) or greater than
    /// HookIndex (this consult — the hook applies only to clauses after its own
    /// definition, matching SWI/Scryer order-sensitivity).</summary>
    internal int _consultExpandPos = -1;

    /// <summary>Consult nesting depth (1 = top-level). A library loaded mid-consult
    /// via <c>use_module</c> consults at depth &gt; 1 — the in-file term_expansion
    /// re-expansion pass, which runs sub-queries, must not run there: those queries
    /// mid-outer-consult corrupt the outer consult's compile state. Such a library's
    /// re-expansion is a no-op anyway (its hooks target the outer file's clauses,
    /// which the outer file's own consult expands).</summary>
    internal int _consultDepth;

    /// <summary>The consult in progress, by a number no other consult shares
    /// (0 outside one); restored when a nested consult returns. A shim's
    /// expansion hook keys once-per-source output on it.</summary>
    internal long _currentLoadSerial;
    private long _loadSerialCounter;

    /// <summary>A fresh number for a consult that starts.</summary>
    internal long NextLoadSerial() => ++_loadSerialCounter;

    /// <summary>Arity-Prolog recorded database.
    /// Lazily constructed on first access so engines that never use it
    /// pay nothing.</summary>
    private RecordedDatabase? _records;
    internal RecordedDatabase Records => _records ??= new RecordedDatabase();

    /// <summary>per-engine pseudo-random generator
    /// behind <c>random/1</c>, <c>random_between/3</c> and
    /// <c>randomize/1</c>. Seedable via Randomize; defaults to a seed
    /// of its own on first access.</summary>
    private System.Random? _random;
    internal System.Random Random => _random ??= NewRandom();
    System.Random Shumway.Builtins.IRandomHost.Random => Random;   // arith random/1
    bool Shumway.Builtins.IQuotedAtomHost.ArityQuotes => _flags.ArityCompat;

    // .NET Framework seeds a Random made without a seed from the tick count:
    // two engines that draw their first number in the same tick draw the same
    // sequence. .NET seeds each one apart, and a seed given there selects the
    // legacy algorithm, so only Framework gets one.
    private static System.Random NewRandom()
#if NETFRAMEWORK
        => new System.Random(System.Guid.NewGuid().GetHashCode());
#else
        => new System.Random();
#endif

    /// <summary>Replaces the per-engine random generator with one
    /// seeded by <paramref name="seed"/>. Backs <c>randomize/1</c>.</summary>
    public void Randomize(int seed) => _random = new System.Random(seed);

    /// <summary>Per-engine stream registry. Owns every
    /// open stream, the alias map, and the current-input /
    /// current-output cursors. Lazily built on first access so an
    /// engine that never touches streams pays nothing.</summary>
    private StreamRegistry? _streams;
    internal StreamRegistry Streams =>
        _streams ??= new StreamRegistry(new FollowingWriter(() => Out), In,
            new FollowingWriter(() => Error)) { ArityCompat = () => _flags.ArityCompat };

    /// <summary>Arity has no exceptions: its programs read past the end of a
    /// file and expect end_of_file again, so a stream opened under the mode
    /// defaults to eof_action(eof_code).</summary>
    internal void UseArityStreamDefaults(bool on)
    {
        Streams.DefaultEofAction = on ? "eof_code" : "error";
        // What the program reads as it runs is written as its sources are.
        _operators.UseArityOperators(on);
    }

    /// <summary>Closes every stream the program left open, the standard ones
    /// apart, so that what it wrote reaches its files. For a host that is done
    /// with the engine or whose process ends: <c>halt/0</c> ends the query and
    /// closes nothing. Not while a query runs.</summary>
    public void CloseStreams()
    {
        if (_streams is not null) Shumway.Builtins.StreamBuiltins.CloseAll(_streams);
    }

    /// <summary>Activation-wide mutable flag state. Builtins
    /// <c>set_prolog_flag/2</c> and <c>current_prolog_flag/2</c> read
    /// and write here. The parser instances created during ConsultString
    /// and SetupQuery receive the same instance by reference, so a
    /// <c>:- set_prolog_flag(double_quotes, codes).</c> directive at the
    /// top of a source affects every subsequent parse of that source
    /// and every query made against this engine.</summary>
    internal readonly PrologFlags _flags = new();

    /// <summary>Diagnostic accessor for the flag state. Tests
    /// can read <see cref="PrologFlags.DoubleQuotes"/> through this to
    /// verify <c>set_prolog_flag</c> took effect, but mutations should
    /// go through the builtin or a future host-side API.</summary>
    public PrologFlags Flags => _flags;

    /// <summary>The dynamic-predicate clause store (extracted component):
    /// which functors are dynamic and the ordered clause list each holds.
    /// The bytecode-level machinery (trampolines, chains, snapshots) stays
    /// on this engine and consults the store as its source of truth.</summary>
    internal readonly DynamicClauseStore _dynStore = new();

    /// <summary>ADR-034 — dynamic functor ids mutated at any point in this
    /// host's lifetime. Shared by reference into every per-query
    /// <see cref="Activation"/> (see <see cref="Activation.MutatedDynamicFids"/>) so
    /// baked clause-entry staleness tests see a mid-query mutation
    /// immediately. Grows monotonically; never cleared (a caller whose IL
    /// embeds a stale snapshot must stay on its fallback path for the rest of
    /// the process — re-linking or re-promotion is the way back).</summary>
    private readonly HashSet<int> _mutatedDynamicFids = new();

    // ----- Heap-buffer pool -----
    // Extracted component: see HeapBufferPool. One slot, decayed-peak
    // retention; handed to activations at setup, reclaimed at death.
    private readonly HeapBufferPool _heapPool = new();

    /// <summary>Test hook — the pooled buffer's capacity in cells (0 = empty).</summary>
    internal long PooledHeapCapacityCells => _heapPool.CapacityCells;



    // the generation lives in a shared GenerationBox handed to
    // every Activation this host sets up, so enter_dynamic samples it with a
    // field read instead of a Func<long> invoke per dynamic call. The one
    // bump site is InvalidateDynamicCache (every assertz / asserta /
    // retract / abolish funnels through it).
    internal readonly Shumway.Core.GenerationBox _dbGeneration = new();

    /// <summary>A monotonic counter bumped by every <c>assertz</c> /
    /// <c>asserta</c> / <c>retract</c> / <c>abolish</c> — the
    /// logical-update-view clock of ADR-015. A query captures the value at
    /// start; a later chunk (C) has a dynamic-predicate call see only the
    /// clauses whose born/died range contains the captured value, so a
    /// goal observes the database as of when that goal began. Chunk A
    /// (this) lays the counter; the born/died clause stamps that consume
    /// it land with the dynamic-dispatch chunk that reads them. Also a
    /// useful public signal: an embedder can detect whether the dynamic
    /// database changed since it last looked.</summary>
    public long DbGeneration => _dbGeneration.Value;

    /// <summary>Head functor ids of every predicate defined by the auto-loaded
    /// prelude (<see cref="Prelude.Source"/>). These are library predicates —
    /// ISO / de-facto standards like <c>member/2</c>, <c>sub_atom/5</c>,
    /// <c>msort/2</c>, <c>subsumes_term/2</c>, <c>maplist/N</c> — implemented
    /// in Prolog rather than C#, so <see cref="Shumway.Builtins.BuiltinsRegistry"/>
    /// doesn't know them. <c>predicate_property/2</c> nonetheless reports them
    /// as <c>built_in</c> (they are not user-defined and cannot be modified),
    /// which is what a client like Logtalk's linter checks to decide a call is
    /// to a known system predicate rather than an undefined one.</summary>
    internal readonly HashSet<int> _preludeFunctors = new();

    /// <summary>A predicate the prelude or a library provides and the program
    /// has not redefined (ADR-059): library surface, not the program's.</summary>
    internal bool IsPreludeFunctor(int functorId)
        => _preludeFunctors.Contains(functorId) && !_redefinedFunctors.Contains(functorId);

    /// <summary>Whether the predicate is compiled with the names of arithmetic
    /// as arity_compat reads them (<c>mod</c>, <c>log</c>, <c>ln</c>): the
    /// program's under the mode. The prelude and a module with module/2 keep
    /// the standard's.</summary>
    internal bool ArityArithmeticOf(int functorId)
    {
        if (!_flags.ArityCompat || _preludeFunctors.Contains(functorId)) return false;
        return !TryDemangleModule(functorId, out string module, out _)
            || (module != Prelude.ModuleName
                && !(_modules.TryGetValue(module, out var manifest) && manifest.IsExportQualified));
    }

    /// <summary>ADR-059 — library predicates a file in the global module
    /// redefined. Their clauses are the program's, so the introspection
    /// reports them as such.</summary>
    internal readonly HashSet<int> _redefinedFunctors = new();

    /// <summary>ADR-059 — the predicates a library loaded into the global
    /// module defined; a subset of <see cref="_preludeFunctors"/>.</summary>
    internal readonly HashSet<int> _libraryFunctors = new();

    /// <summary>ADR-059 (Arity amendment): a program linked from
    /// modules compiled under arity_compat is loaded. Not the flag itself,
    /// which is how text is read.</summary>
    internal bool _arityProgramLoaded;

    /// <summary>ADR-059 (Arity amendment): prelude predicates a
    /// module of an arity program defines public or dynamic. The bare name is
    /// the program's, for every caller.</summary>
    internal readonly HashSet<int> _replacedPreludeFunctors = new();

    /// <summary>Records that a loaded arity program defines the prelude's
    /// <paramref name="functorId"/> for itself.</summary>
    internal void NoteReplacedByProgram(int functorId)
    {
        if (!_replacedPreludeFunctors.Add(functorId)) return;
        _redefinedFunctors.Add(functorId);
        _metaArgSpecCache.Clear();
        // The engine's compiled code for the name is the engine's predicate.
        IlPromotion.ForgetOfferedCode(functorId);
        InvalidateIlForFunctor(functorId);
        IlPromotion.StaticClausesChanged(functorId);
        KeepThePreludesOwn(functorId);
    }

    /// <summary>The prelude's own predicate of each name an arity program
    /// replaced: the bare functor, and the prelude's private name for it.</summary>
    internal readonly Dictionary<int, int> _preludeOwnNames = new();

    /// <summary>The prelude's predicates that were linked again for
    /// <see cref="_preludeOwnNames"/>: as loaded, and as they are now.</summary>
    internal readonly Dictionary<Shumway.Compiler.Wam.CompiledPredicate, Shumway.Compiler.Wam.CompiledPredicate>
        _preludeRelinked = new();

    /// <summary>Compiled code that came with the prelude is not used: it
    /// calls by the bare name a predicate that is no longer the prelude's.</summary>
    internal bool _preludeCodeWithheld;

    // ADR-059 (Arity amendment): the prelude goes on calling its
    // own. Its predicate of the name moves to the prelude's private name for
    // it, as a module's local has, and the prelude's predicates that call
    // the bare name call that one. Only a prelude loaded from its compiled
    // code can be linked again; one consulted from source keeps the bare name.
    private void KeepThePreludesOwn(int functorId)
    {
        if (!_precompiledModules.TryGetValue(Prelude.ModuleName, out var prelude)) return;
        bool defined = false;
        foreach (var p in prelude.Predicates)
            if (p.FunctorId == functorId) { defined = true; break; }
        if (!defined) return;
        int ownName = MangleFunctor(Prelude.ModuleName, functorId);
        _preludeOwnNames[functorId] = ownName;
        _preludeFunctors.Add(ownName);
        if (!_precompiledModuleLocals.TryGetValue(Prelude.ModuleName, out var locals))
            _precompiledModuleLocals[Prelude.ModuleName] = locals = new HashSet<int>();
        locals.Add(functorId);

        bool calledByThePrelude = false;
        foreach (var p in prelude.Predicates)
        {
            bool calls = false;
            foreach (var site in p.CallSites)
            {
                if (!_preludeOwnNames.ContainsKey(site.CalleeFunctorId)) continue;
                calls = true;
                if (site.CalleeFunctorId == functorId && p.FunctorId != functorId) calledByThePrelude = true;
            }
            bool moved = _preludeOwnNames.TryGetValue(p.FunctorId, out int movedTo);
            if (!calls && !moved) continue;
            var sites = new Shumway.Compiler.Wam.CallSite[p.CallSites.Count];
            for (int i = 0; i < sites.Length; i++)
            {
                var site = p.CallSites[i];
                sites[i] = _preludeOwnNames.TryGetValue(site.CalleeFunctorId, out int callee)
                    ? site with { CalleeFunctorId = callee } : site;
            }
            var relinked = new Shumway.Compiler.Wam.CompiledPredicate(
                p.Bytecode, moved ? movedTo : p.FunctorId, p.Arity, p.ClauseCount, sites,
                p.DispatchSites, p.SwitchTables, p.SwitchTableIdSites,
                p.SourcePosition, p.ClauseSourcePositions)
            { PoolsRef = p.PoolsRef, LiteralView = p.LiteralView, DebugStops = p.DebugStops, DebugFrames = p.DebugFrames };
            // The bare name stays registered only while it is the prelude's.
            if (moved && _precompiledStaticPredicates.TryGetValue(p.FunctorId, out var bare)
                && (ReferenceEquals(bare, p)
                    || (_preludeRelinked.TryGetValue(p, out var earlier) && ReferenceEquals(bare, earlier))))
                _precompiledStaticPredicates.Remove(p.FunctorId);
            _preludeRelinked[p] = relinked;
            _precompiledStaticPredicates[relinked.FunctorId] = relinked;
        }
        if (calledByThePrelude) WithholdPreludeCode();
        _staticLink = null;
        _staticPredicateCache.Clear();
        _skipCompileMergedCache = null;
        InvalidatePersistent();
    }

    // Compiled ahead, the prelude's code calls by the bare name what it
    // called when it was compiled: none of it is served or offered again,
    // and the prelude promotes from its bytecode like any program.
    private void WithholdPreludeCode()
    {
        if (_preludeCodeWithheld) return;
        _preludeCodeWithheld = true;
        // Every predicate of the prelude, the helpers its clauses were
        // compiled into among them: those are known by their own names only.
        var all = new HashSet<int>(_preludeFunctors);
        if (_precompiledModules.TryGetValue(Prelude.ModuleName, out var prelude))
            foreach (var p in prelude.Predicates) all.Add(p.FunctorId);
        foreach (int fid in all)
        {
            IlPromotion.ForgetOfferedCode(fid);
            _regionMemberAliases.Remove(fid);
            ClearLiveIlSlots(fid);
        }
    }

    private static readonly int IfThenFunctor =
        FunctorTable.Intern(AtomTable.Intern("ifthen", permanent: true).Id, 2);
    private static readonly int IfThenElseFunctor =
        FunctorTable.Intern(AtomTable.Intern("ifthenelse", permanent: true).Id, 3);

    /// <summary>ifthen/2 and ifthenelse/3: control constructs of the engine,
    /// lowered where they are written and routed by the meta-call, so no
    /// program or module defines or declares them, under arity_compat too.
    /// Their kind stays engine: they are not ISO's.</summary>
    internal static bool IsEngineControlFunctor(int functorId)
        => functorId == IfThenFunctor || functorId == IfThenElseFunctor;

    /// <summary><see cref="IsEngineControlFunctor"/> by name.</summary>
    internal static bool IsEngineControlName(string name, int arity)
        => (name, arity) is ("ifthen", 2) or ("ifthenelse", 3);

    /// <summary>ADR-059 — the kind of a system predicate, or null for a
    /// predicate the system does not provide. The compiler lowers the control
    /// connectives and \+/1, which have no entry of their own; everything else
    /// takes the kind its registration or prelude documentation declares. An
    /// undocumented prelude predicate is engine, one a library brought is
    /// library.</summary>
    internal Shumway.Builtins.PredicateKind? SystemKindOf(int functorId)
    {
        var (atomId, arity) = FunctorTable.Lookup(functorId);
        if (KnownKindOf(AtomTable.GetById(atomId)?.Name ?? "", arity, functorId) is { } known)
            return known;
        if (_libraryFunctors.Contains(functorId))
            return Shumway.Builtins.PredicateKind.Library;
        if (_preludeFunctors.Contains(functorId))
            return Shumway.Builtins.PredicateKind.Engine;
        return null;
    }

    /// <summary>The kind <see cref="SystemKindOf"/> knows without an engine:
    /// the connectives, the builtins written in C# and the predicates the
    /// prelude documents. What a toolchain decides a source may define.</summary>
    internal static Shumway.Builtins.PredicateKind? StaticSystemKindOf(string name, int arity)
        // Not permanent: asking about a name must not pin it against the atom GC.
        => KnownKindOf(name, arity, FunctorTable.Intern(AtomTable.Intern(name).Id, arity));

    private static Shumway.Builtins.PredicateKind? KnownKindOf(string name, int arity, int functorId)
    {
        if ((name, arity) is (",", 2) or (";", 2) or ("->", 2) or ("*->", 2) or ("!", 0))
            return Shumway.Builtins.PredicateKind.Control;
        if ((name, arity) is ("\\+", 1))
            return Shumway.Builtins.PredicateKind.Iso;
        if (Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(functorId, out int id))
            return Shumway.Builtins.BuiltinsRegistry.GetById(id).Kind;
        return PredicateDoc.KindOf(name, arity);
    }

    /// <summary>A system predicate no program adds clauses to, whatever it
    /// declares: a control construct, an ISO builtin, or a goal the compiler
    /// lowers where it is written. Some have no clauses to be static by
    /// (not/1), so the absence of a definition does not make them free for
    /// assert to take.</summary>
    internal bool IsClosedSystemPredicate(int functorId)
    {
        if (IsEngineControlFunctor(functorId)) return true;
        var (atomId, arity) = FunctorTable.Lookup(functorId);
        string name = AtomTable.GetById(atomId)?.Name ?? "";
        return ConsultPipeline.IsLoweredGoal(name, arity)
            || SystemKindOf(functorId) is Shumway.Builtins.PredicateKind.Control
                or Shumway.Builtins.PredicateKind.Iso;
    }

    /// <summary>The sink that I/O builtins (<c>write/1</c>, <c>nl/0</c>,
    /// <c>writeln/1</c>) write into. Defaults to <see cref="System.Console.Out"/>;
    /// swap in a <see cref="System.IO.StringWriter"/> to capture program
    /// output in tests.</summary>
    public System.IO.TextWriter Out { get; set; } = Console.Out;

    /// <summary>The output redirections <c>with_output_to/2</c> has open —
    /// its goal runs in the live engine with the stream registry's current
    /// output pointed at an in-memory stream; <c>'$wot_end'</c> restores the
    /// displaced handle. A stack, because captures nest.</summary>
    internal System.Collections.Generic.Stack<(Shumway.Core.StreamHandle Prev,
        Shumway.Core.StreamHandle Mem, System.IO.StringWriter Sw,
        System.IO.TextWriter PrevOut)>? WotStack;

    /// <summary>Where load-time warnings go: a directive that failed, a
    /// <c>use_module</c> target that is not there, a directive nobody
    /// recognises. Defaults to standard error, which is right for a console
    /// host and invisible in one that has no console — a browser page would
    /// otherwise load a program that quietly did not load part of itself.
    /// Point it at the same writer as <see cref="Out"/> to have them read as
    /// one stream.</summary>
    /// Resolved late rather than captured at construction: unset, it is standard
    /// error, so redirecting the console after building an engine still works.
    public System.IO.TextWriter Warnings
    {
        get => _warnings ?? Console.Error;
        set => _warnings = value;
    }

    private System.IO.TextWriter? _warnings;

    /// <summary>Told true when an <c>initialization/1</c> goal of a file or a
    /// bundle starts and false when it ends, nested when one loads another:
    /// a host that shows a consult shows a running program meanwhile.</summary>
    public Action<bool>? InitializationRunning { get; set; }

    /// <summary>What <c>user_error</c> writes to. Defaults to standard
    /// error. A host with several engines gives each its own, so one
    /// engine's diagnostics do not come out among another's. Resolved
    /// late, like <see cref="Warnings"/>.</summary>
    public System.IO.TextWriter Error
    {
        get => _error ?? Console.Error;
        set => _error = value;
    }

    private System.IO.TextWriter? _error;

    // For http_download/2: its cookies are this engine's.
    private System.Net.Http.HttpClient? _httpClient;

    internal System.Net.Http.HttpClient HttpClient => _httpClient ??= new System.Net.Http.HttpClient();

    // ADR-071. Shared with every activation of this engine.
    internal readonly Shumway.Core.EngineDirectory _directory = new();

    /// <summary>Chooses what this engine's working directory is (ADR-071).
    /// The host may call it at any time; a program cannot change the scope.
    ///
    /// <para><see cref="CwdScope.Engine"/> gives the engine a directory of its
    /// own, starting at <paramref name="initialDirectory"/>, or where the
    /// engine stands now when null. While it lasts the engine neither reads
    /// nor changes the process directory: <c>working_directory/2</c> moves
    /// this engine only, and every relative path the engine resolves, from
    /// Prolog or from a host call such as <see cref="ConsultFile(string)"/>,
    /// is relative to it.</para>
    ///
    /// <para><see cref="CwdScope.Process"/> is what an engine has without this
    /// call: the process directory, which every engine of the process
    /// shares. Going back to it drops the engine's own directory.</para></summary>
    /// <exception cref="ArgumentException">An initial directory was given
    /// with <see cref="CwdScope.Process"/>.</exception>
    /// <exception cref="DirectoryNotFoundException">The initial directory
    /// does not exist.</exception>
    public void SetCwdScope(CwdScope scope, string? initialDirectory = null)
    {
        if (scope == CwdScope.Process)
        {
            if (initialDirectory is not null)
                throw new ArgumentException(
                    "The process scope has no initial directory.", nameof(initialDirectory));
            _directory.UseProcess();
            return;
        }
        _directory.UseOwn(initialDirectory);
    }

    /// <summary>What the programs of this engine may reach outside it: the
    /// directories they may read and write, the network, other programs, the
    /// environment variables and native code (ADR-010). Null, as it starts, gives
    /// them every right the process has. What is refused raises
    /// <c>permission_error</c>. The host sets it before it loads a program it does
    /// not trust; a program cannot change it.</summary>
    public Shumway.Core.EngineAccess? Access
    {
        get => _directory.Access;
        set => _directory.Access = value;
    }

    /// <summary>Raises <c>permission_error(access, native_code, <paramref name="what"/>)</c>
    /// when the programs of this engine may not bring native code.</summary>
    internal void CheckNativeCode(string what)
    {
        if (_directory.Access is { NativeCode: false })
            throw new PrologRuntimeException("permission_error", "access,native_code",
                (object)new AtomTerm(what));
    }

    /// <summary>What this engine's working directory is: see
    /// <see cref="SetCwdScope"/>.</summary>
    public CwdScope CwdScope => _directory.IsPerEngine ? CwdScope.Engine : CwdScope.Process;

    /// <summary>The directory this engine resolves relative paths against:
    /// its own under <see cref="CwdScope.Engine"/>, the process directory
    /// otherwise. Absolute, in the host's form. Setting it is what
    /// <c>working_directory/2</c> does: under <see cref="CwdScope.Engine"/> it
    /// moves this engine, under <see cref="CwdScope.Process"/> the whole
    /// process. A relative value is relative to the current one.</summary>
    /// <exception cref="DirectoryNotFoundException">The directory does not
    /// exist.</exception>
    public string WorkingDirectory
    {
        get => _directory.Current;
        set => _directory.Change(value);
    }

    /// <summary>The path to hand to the operating system for
    /// <paramref name="path"/>, as the engine's builtins resolve it (ADR-071).
    /// For a foreign predicate that takes a file name. An engine on the
    /// process directory returns the path unchanged.</summary>
    public string ResolvePath(string path) => _directory.Resolve(path);

    /// <summary>Whether a solution's values are materialized only as far as
    /// the answer will be shown. Off by default: an embedder's <c>Query</c>
    /// hands back the whole term, always.
    ///
    /// <para>A top level turns it on, because its answers exist to be looked at
    /// and it elides them anyway. Eliding afterwards bounds the output and not
    /// the work: measured, an answer of 1.5 million cells spent 1.7s becoming
    /// AST nodes against 0.04s being rendered -- more than solving the query
    /// cost. In WebShumway, with no JIT, the same wait is 25 seconds.</para>
    ///
    /// <para>How far is <c>answer_max_depth</c>, so the flag keeps its meaning
    /// and its documented zero ("print everything") still materializes
    /// everything. The allowance below is in nodes where the flag counts list
    /// elements, and a cons is two nodes plus what its head costs -- it is
    /// deliberately loose, so that what the answer looks like stays the
    /// elision's decision and never this one's.</para></summary>
    public bool ElideAnswersForDisplay { get; set; }

    /// <summary>Whether a clause that does not parse aborts the consult that
    /// met it (raising <c>syntax_error</c>) instead of being reported through
    /// <see cref="Warnings"/> and skipped. Off by default: loading a program
    /// reports the bad clause and carries on, so one broken clause does not
    /// cost a file. A host that compiles rather than loads — the bundle
    /// writer validating hand-built sources — turns it on, because a module
    /// baked quietly missing a clause is worse than a failed build.</summary>
    public bool StrictConsultSyntax { get; set; }

    /// <summary>Nodes to materialize per displayed answer, or 0 for all of
    /// them.</summary>
    internal int AnswerMaterializeLimit =>
        ElideAnswersForDisplay && _displayElisionSuppress == 0
            && Flags.AnswerMaxDepth > 0
            ? Flags.AnswerMaxDepth * 8 + 64
            : 0;

    /// <summary>Non-zero while an internal query's bindings are being read as
    /// data — the expansion hooks read term_expansion's output through a
    /// solution's bindings, and the display limit truncated a hook's returned
    /// clause list there: atts-style libraries lost their generated
    /// predicates, and the elision marker spliced in as clauses of './2'.
    /// The limit is for answers a person looks at, never for these.</summary>
    private int _displayElisionSuppress;

    internal readonly struct ElisionSuppressScope : System.IDisposable
    {
        private readonly PrologEngine _host;
        internal ElisionSuppressScope(PrologEngine host)
        { _host = host; host._displayElisionSuppress++; }
        public void Dispose() => _host._displayElisionSuppress--;
    }

    /// <summary>Suppresses display-bounded materialization until disposed.
    /// Must span the whole enumeration of the query — bindings materialize
    /// lazily, inside MoveNext.</summary>
    internal ElisionSuppressScope SuppressDisplayElision() => new(this);

    /// <summary>Heap-collector totals for this engine, across every query it
    /// has run.
    ///
    /// <para>A query gets a fresh <see cref="Activation"/>, so the collector's
    /// counters live and die with it. That is right for the machine and wrong
    /// for the report: <c>statistics/0</c> is typed at a top level, where the
    /// interesting question is what this session has done, and per-query
    /// counters answered it with the same zeroes every time. SWI's are
    /// session totals; so are these. The dying activation folds its counts in
    /// here (<see cref="AccountGarbageCollection"/>), and the report adds the
    /// activation still running.</para></summary>
    internal long GcRunsTotal { get; private set; }
    internal long GcCompactingTotal { get; private set; }
    internal long GcReclaimedCellsTotal { get; private set; }
    internal long GcLastReclaimedCells { get; private set; }

    /// <summary>Folds a finished activation's collector counts into the
    /// engine's totals. Called once, from the query teardown.</summary>
    internal void AccountGarbageCollection(Activation engine)
    {
        GcRunsTotal += engine.HeapGcRuns;
        GcCompactingTotal += engine.HeapGcCount;
        GcReclaimedCellsTotal += engine.HeapGcReclaimedCells;
        if (engine.HeapGcRuns > 0) GcLastReclaimedCells = engine.HeapGcLastReclaimedCells;
    }

    /// <summary>Reports a load-time warning through <see cref="Warnings"/>.</summary>
    internal void Warn(string message)
    {
        try { Warnings.WriteLine(message); }
        catch { /* a host whose sink is gone must not take the load down */ }
    }

    /// <summary>The <c>library(X)</c> imports that resolved to nothing since
    /// <see cref="ClearUnresolvedImports"/>, most recent last.
    ///
    /// <para>A <c>use_module(library(X))</c> naming a library the search path
    /// does not hold is a warning: it is reported and the load continues, the
    /// way a Prolog system does. The cost is that the warning goes to a text
    /// sink while the caller's result says only whether something threw, so a
    /// consult whose every import resolved to nothing is indistinguishable
    /// from one that worked. That cost is real: a browser measurement ran a
    /// whole clp(Z) benchmark against a page where the library was absent,
    /// reporting timings for predicates that did not exist, because consult
    /// had answered "no error".</para>
    ///
    /// <para>So the fact is recorded as well as written. The error channel is
    /// deliberately untouched: callers that treat any diagnostic as a failure
    /// keep working, and callers that care ask.</para></summary>
    public System.Collections.Generic.IReadOnlyList<string> UnresolvedImports
        => _unresolvedImports;

    private readonly System.Collections.Generic.List<string> _unresolvedImports = new();

    /// <summary>Forgets the imports recorded so far, so a caller can scope the
    /// question to one consult.</summary>
    public void ClearUnresolvedImports() => _unresolvedImports.Clear();

    internal void NoteUnresolvedImport(string libraryName)
    {
        _unresolvedImports.Add(libraryName);
    }

    /// <summary>The source <c>user_input</c> reads from — <c>read/1</c>,
    /// <c>get_char/1</c> and the rest. Null means the host's standard input
    /// (and end-of-file where the host has none, as a browser does). It can be
    /// set at any time, before or after a query: <c>user_input</c> reads from
    /// the new source from its next read on. A reader that also implements
    /// <see cref="Shumway.Core.IKeyReader"/> gives <c>get_unbuffered_char/1</c>
    /// and <c>get_unbuffered_code/1</c> single keys.</summary>
    public System.IO.TextReader? In
    {
        get => _in;
        set
        {
            _in = value;
            // The registry is built at the first query, or earlier by
            // whatever boots the engine; user_input then held the reader of
            // that moment.
            _streams?.SetUserInput(value);
        }
    }
    private System.IO.TextReader? _in;

    /// <summary>Per-engine state for Tier-0 → Tier-1 auto-promotion: an
    /// invocation counter per functor plus a cache of successfully
    /// IL-compiled delegates. A predicate promotes after
    /// <c>Threshold</c> calls (<see cref="IlPromotionStore.DefaultThreshold"/>);
    /// <c>engine.IlPromotion.Threshold = 0</c> keeps the engine on Tier-0.</summary>
    public IlPromotionStore IlPromotion { get; } = new();

    /// <summary>Pre-decoded compiled modules from any bundle loaded
    /// with a <see cref="BundleEntry.CompiledBytecode"/> blob
    ///. Future runtime paths
    /// can consult this cache to skip the WAM compile step entirely
    /// when the consulted source matches a precompiled module — for
    /// now it surfaces purely as a diagnostic property.</summary>
    public IReadOnlyDictionary<string, Shumway.Compiler.Wam.CompiledModule> PrecompiledModules
        => _precompiledModules;
    internal readonly Dictionary<string, Shumway.Compiler.Wam.CompiledModule> _precompiledModules = new();
    /// <summary>Float-literal support — for a precompiled (bundle) predicate, the
    /// float pool its bytecode's <c>get_float</c>/<c>put_float</c> literalIds index
    /// (its own module's <c>FloatLiterals</c>). The IL compiler bakes the value, so
    /// it needs the right pool per fid. Everything else (runtime-compiled clauses,
    /// dynamic snapshots) indexes the engine's live <c>_literalPools.Floats</c>.</summary>
    internal readonly Dictionary<int, IReadOnlyList<double>> _precompiledFloatPool = new();

    /// <summary>Every dynamic functor that currently has clauses. Used by the
    /// persisted-IL build to snapshot dynamic predicates — including ones the
    /// per-query caches deliberately skip because their bytecode references a
    /// pool literal (float / string / bigint), which is exactly the float case the
    /// IL compiler now value-bakes.</summary>
    internal IEnumerable<int> DynamicFunctorsWithClauses()
    {
        foreach (var fid in _dynStore.Functors)
            if (_dynStore.TryGetClauses(fid, out var cs) && cs.Count > 0)
                yield return fid;
    }

    /// <summary>The float-literal pool predicate <paramref name="fid"/>'s bytecode
    /// indexes — wired into <see cref="IlPromotionStore.FloatPoolProvider"/>. After
    /// <see cref="RemapPrecompiledLiterals"/> every predicate's float ids index the
    /// engine's live pool, so this is just the live pool.</summary>
    internal IReadOnlyList<double> FloatPoolForFid(int fid)
        => _precompiledFloatPool.TryGetValue(fid, out var pool)
            ? pool
            : _literalPools.Floats.Items;

    /// <summary>ADR-063: the image pool a predicate's <c>put_blit</c> ids
    /// index. Every id indexes the live pool: a loaded module's are remapped
    /// into it, and persisted IL carries the image in its patch.</summary>
    internal IReadOnlyList<Shumway.Core.TermImage> ImagePoolForFid(int fid)
        => _literalPools.Images.Items;

    /// <summary>The packed-text pool a predicate's <c>get_pstr</c> /
    /// <c>put_pstr</c> ids index: the live pool, as the images'.</summary>
    internal IReadOnlyList<Shumway.Core.TextLiteral> StringPoolForFid(int fid)
        => _literalPools.Strings.Items;


    /// <summary>Remaps a source-less precompiled module's float / string / bigint
    /// literal ids from its module-local pools into this engine's shared
    /// <see cref="_literalPools"/>, rewriting the bytecode operands in place. See the
    /// call site in <c>LoadEntryFromBytecode</c> for why.</summary>
    internal void RemapPrecompiledLiterals(Shumway.Compiler.Wam.CompiledModule module)
    {
        var floats = module.FloatLiterals;
        var strings = module.StringLiterals;
        var bigints = module.BigIntLiterals;
        var images = module.ImageLiterals;
        if (floats.Count == 0 && strings.Count == 0 && bigints.Count == 0 && images.Count == 0) return;
        foreach (var pred in module.Predicates)
        {
            byte[] code = pred.Bytecode;
            int pc = 0;
            while (pc < code.Length)
            {
                var info = Shumway.Core.OpcodeTable.Get(code[pc]);
                if (!info.IsDefined || info.Size == 0) break;   // corrupt — stop walking
                switch ((Shumway.Core.Opcode)code[pc])
                {
                    case Shumway.Core.Opcode.GetFloat:
                    case Shumway.Core.Opcode.PutFloat:
                    case Shumway.Core.Opcode.UnifyFloat:
                        RemapLit(code, pc + 1, floats, _literalPools.Floats);
                        break;
                    case Shumway.Core.Opcode.GetBigInt:
                    case Shumway.Core.Opcode.PutBigInt:
                    case Shumway.Core.Opcode.UnifyBigInt:
                        RemapLit(code, pc + 1, bigints, _literalPools.BigInts);
                        break;
                    // ADR-039: both ids of a rational name the BigInt pool.
                    case Shumway.Core.Opcode.GetRational:
                    case Shumway.Core.Opcode.PutRational:
                    case Shumway.Core.Opcode.UnifyRational:
                        RemapLit(code, pc + 1, bigints, _literalPools.BigInts);
                        RemapLit(code, pc + 5, bigints, _literalPools.BigInts);
                        break;
                    case Shumway.Core.Opcode.GetPstr:
                    case Shumway.Core.Opcode.PutPstr:
                        RemapLit(code, pc + 1, strings, _literalPools.Strings);
                        break;
                    case Shumway.Core.Opcode.PutBlit:   // ADR-063
                    case Shumway.Core.Opcode.GetBlit:
                    case Shumway.Core.Opcode.UnifyBlit:
                        RemapLit(code, pc + 1, images, _literalPools.Images);
                        break;
                    case Shumway.Core.Opcode.AEvalPush:
                    {
                        // <kind:4> <operand:4>; kind 1 = bigint lit, 2 = float lit.
                        int kind = Shumway.Core.BytecodeIO.ReadInt32(code, pc + 1);
                        if (kind == 2) RemapLit(code, pc + 5, floats, _literalPools.Floats);
                        else if (kind == 1) RemapLit(code, pc + 5, bigints, _literalPools.BigInts);
                        break;
                    }
                }
                pc += info.Size;
            }
        }
    }

    private static void RemapLit<T>(byte[] code, int off,
        IReadOnlyList<T> srcPool, Shumway.Compiler.Wam.LiteralPool<T> dstPool)
        where T : notnull
    {
        int oldId = Shumway.Core.BytecodeIO.ReadInt32(code, off);
        if ((uint)oldId >= (uint)srcPool.Count) return;   // defensive
        // A loaded module's code is static: its literals stay.
        int newId = dstPool.InternPinned(srcPool[oldId]);
        if (newId != oldId) Shumway.Core.BytecodeIO.WriteInt32(code, off, newId);
    }

    // most-recent query's functor→address map, for the
    // profiler's address→name resolution. Null until the first query
    // under a profiling build.
    private IReadOnlyDictionary<int, int>? _profileFunctorAddresses;

    /// <summary>renders the current <see cref="Shumway.Core.Profiler"/>
    /// report, resolving recorded callee addresses to <c>Name/Arity</c>
    /// via the most recent query's link and builtin ids via the
    /// registry. Returns the empty string in a non-profile build.</summary>
    public string ProfileReport(int top = 25)
    {
        if (!Shumway.Core.Profiler.Enabled) return string.Empty;

        // Invert functor→address once for the address→name lookup.
        var addrToName = new Dictionary<int, string>();
        if (_profileFunctorAddresses is not null)
            foreach (var (fid, addr) in _profileFunctorAddresses)
            {
                var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
                string name = Shumway.Core.AtomTable.GetById(atomId)?.Name ?? $"fid{fid}";
                addrToName[addr] = $"{name}/{arity}";
            }

        // nearest-predicate-at-or-below resolver for pc-keyed counters
        // (retry_me_else attribution) — a clause's retry pc sits inside its
        // predicate's code range, past the entry address.
        var sortedAddrs = addrToName.Keys.ToArray();
        Array.Sort(sortedAddrs);
        string? NearestName(int pc)
        {
            int lo = 0, hi = sortedAddrs.Length - 1, best = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (sortedAddrs[mid] <= pc) { best = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return best >= 0 ? addrToName[sortedAddrs[best]] : null;
        }

        return Shumway.Core.Profiler.Report(
            addressName: a => addrToName.TryGetValue(a, out var n) ? n : null,
            builtinName: id =>
            {
                var e = Shumway.Builtins.BuiltinsRegistry.GetById(id);
                return $"{e.Name}/{e.Arity}";
            },
            top: top,
            nearestPredicateName: NearestName);
    }

    /// <summary>per-module set of bare (un-mangled) local
    /// functor ids contributed by a bundle loaded via
    /// <see cref="LoadEntryFromBytecode"/>. A bundle's predicates are
    /// already compiled (and mangled <c>module$name</c>), so
    /// <c>ComputeLocalFunctors</c> — which walks <c>manifest.Clauses</c>
    /// — can't rediscover them at query setup (manifest.Clauses is
    /// empty for a bundled module). SetupQueryFromTerm folds these bare
    /// fids into the module's locals so a dynamic clause's body call to
    /// a bundled local predicate gets the same mangling the bundle's
    /// own bytecode used.</summary>
    internal readonly Dictionary<string, HashSet<int>> _precompiledModuleLocals = new();

    /// <summary>Snapshot of the most recent query's call stack as a
    /// list of <c>Name/Arity</c> predicate indicators.
    /// Captured automatically when a runtime error escapes; available
    /// via <see cref="ShumwayPrologException.StackTrace"/>.</summary>
    public IReadOnlyList<(string Name, int Arity)> LastErrorStackTrace { get; private set; }
        = Array.Empty<(string, int)>();

    /// <summary>Source-position-enriched view of
    /// <see cref="LastErrorStackTrace"/>. Each frame carries
    /// the first-clause <c>SourcePosition</c> of the predicate, when
    /// the bytecode came from a source consult; synthetic predicates
    /// surface as <see cref="Shumway.Compiler.Lexer.SourcePosition.Start"/>.</summary>
    public IReadOnlyList<StackFrame> LastErrorStackTraceWithPositions { get; private set; }
        = Array.Empty<StackFrame>();

    /// <summary>One frame in <see cref="LastErrorStackTraceWithPositions"/>:
    /// the predicate's <c>Name/Arity</c> plus the source position of its
    /// first clause (or <see cref="Shumway.Compiler.Lexer.SourcePosition.Start"/>
    /// for synthetic / blob-loaded predicates without source info).
    ///
    /// <para><see cref="IsInternal"/> marks a frame the user did not write —
    /// the prelude, a bundled library, an opaque module (the ADR-035
    /// non-debuggable set). Its <see cref="Position"/> indexes source the
    /// user has no file for, so a diagnostic reports such a frame without a
    /// line number rather than quoting one that points nowhere.</para></summary>
    public readonly record struct StackFrame(
        string Name, int Arity, Shumway.Compiler.Lexer.SourcePosition Position,
        bool IsInternal = false)
    {
        public override string ToString()
        {
            // "name/arity at line:col" reads naturally in trace lines.
            if (IsInternal
                || (Position.Line <= 1 && Position.Column <= 1 && Position.Offset == 0))
                return $"{Name}/{Arity}";
            return $"{Name}/{Arity} at {Position}";
        }
    }

    /// <summary>The address map of the program <paramref name="engine"/>
    /// runs; the host's current one only for an activation the host did not
    /// link. A query nested in another replaces the host's current map.</summary>
    internal IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? PredicatesByAddressOf(
        Shumway.Core.Activation engine)
        => (engine.HostProgram as LinkedProgram)?.Map ?? _cur.Map;

    /// <summary>Diagnostic access for the <c>'$cp_owners'/0</c> builtin (CP-owner
    /// attribution by nearest-predicate-below floor search).</summary>
    internal IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? PredicatesByAddressForDiag
        => _cur.Map;

    /// <summary>Diagnostic accessor for the most recently linked query's
    /// address → predicate map. Used by tests that need to verify which
    /// predicate instances ended up in the linked program (e.g. confirming
    /// the bundle skip-compile path reused the cached
    /// <see cref="Shumway.Compiler.Wam.CompiledPredicate"/> by reference).
    /// Returns <c>null</c> before the first query runs.</summary>
    public IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate>? CurrentPredicatesByAddressForTest
        => _cur.Map;

    public PrologEngine() : this(consultPrelude: true) { }

    /// <summary>Bare construction: when <paramref name="consultPrelude"/> is
    /// <c>false</c> the engine starts without the internal prelude. Used by
    /// <see cref="FromBundle(Bundle)"/> so a bundle that bakes a precompiled
    /// prelude (shumway-link <c>--exe</c> / <c>--stdlib</c>) supplies it
    /// instead of the engine paying the parse + compile at startup. A bare
    /// engine is unusable until a prelude is installed (the bundle's, or the
    /// FromBundle fallback consult).</summary>
    internal PrologEngine(bool consultPrelude)
    {
        // The standard builtins (=/2, ==/2, etc.) need to be registered before
        // the WAM compiler can recognise them. EnsureRegistered is idempotent.
        Shumway.Builtins.StandardBuiltins.EnsureRegistered();
        // Meta-builtins (findall/3 etc.) live in the Embedding layer because
        // they spawn sub-PrologEngines — Builtins can't reference Embedding.
        MetaBuiltins.EnsureRegistered();
        SeedControlMetaTemplates();
        // An image's atoms live while code names its pool entry (ADR-003).
        // Weakly: the process's cache of static links keeps the pools of the
        // engine that linked, and must not keep the engine with them.
        var self = new WeakReference<PrologEngine>(this);
        _literalPools.Images.OnNamed = image =>
        {
            if (self.TryGetTarget(out var engine)) engine.RetainCode(ImageAtomIds(image));
        };
        _literalPools.Images.OnUnnamed = image =>
        {
            if (self.TryGetTarget(out var engine)) engine.DropCode(ImageAtomIds(image));
        };
        // A fact kept as the image of its head claims its atoms while the store holds it.
        _dynStore.ClaimAtoms = RetainCode;
        _dynStore.ReleaseAtoms = DropCode;

        // Every operator defined (a `:- op` applies here at parse time) is
        // routed to the active consult's collection frame, so the
        // separate-compilation tool can attribute operators per module.
        _operators.OnDefine = (name, precedence, type) =>
        {
            if (_opCollect.Count > 0) _opCollect.Peek().Ops.Add((name, precedence, type));
        };

        // ADR-022 item 2 — let Tier-1 IL inline this engine's native blocks at
        // their `$native_run` call sites. The provider returns null until a block
        // is registered, so non-native programs pay nothing.
        IlPromotion.NativeInlineProvider = GetNativeInlineContext;
        // What is compiled while arity_compat is on is compiled for it: its
        // calls to the mode's predicates fail where they stand.
        IlPromotion.BuiltinGuardProvider = () => _flags.ArityCompat ? ArityPredicates.IsGuarded : null;
        _flags.ArityCompatChanged = DropCodeOverDynamicClauses;
        Shumway.Compiler.Il.IlBuiltinGuard.ErrorIsFailure ??= static (engine, raised)
            => engine.Host is PrologEngine host && host.BuiltinErrorFails(engine, raised);
        IlPromotion.PromotabilityChanged = () =>
        {
            _staticRelinkPending = true;
            InvalidateLayout(statics: false, "PromotabilityChanged");
        };
        // ADR-023 — let a read-hot, mutation-cold `:- dynamic` predicate run as
        // Tier-1 IL (a snapshot of its visible clauses), evicted on any mutation.
        IlPromotion.DynamicSnapshotProvider = BuildDynamicSnapshot;
        IlPromotion.SnapshotInstructionsAtLeastProvider = SnapshotInstructionsAtLeast;
        IlPromotion.ShadowSnapshotProvider = BuildShadowSnapshot;
        IlPromotion.FactTableAnswersProvider = ChainPatcher.FactTableAnswers;
        IlPromotion.ShadowOfSnapshotProvider = BuildShadowSnapshot;
        IlPromotion.HeldFloorProvider = HeldFloorOf;
        IlPromotion.DynamicDigestProvider = DynamicClauseDigest;
        IlPromotion.FloatPoolProvider = FloatPoolForFid;
        IlPromotion.ImagePoolProvider = ImagePoolForFid;
        IlPromotion.StringPoolProvider = StringPoolForFid;
        IlPromotion.OnDelegateEvicted = ClearLiveIlSlots;
        // Compiled code claims its atoms while it can run (ADR-003).
        IlPromotion.RetainAtoms = RetainCode;
        IlPromotion.AsHostChange = HostChange;
        IlPromotion.DropAtoms = DropCode;
        IlPromotion.LiveActivations = () => ChainPatcher.LiveActivations();
        IlPromotion.DeoptRetired = DeoptRetired;

        if (consultPrelude) InstallPrelude();
    }

    /// <summary>Installs the internal prelude: Prolog-level definitions of
    /// library predicates (member/2, clause/2, current_predicate/1...) that
    /// ride the standard WAM choice-point machinery instead of faking
    /// backtracking inside a single-shot builtin. Taken compiled from the
    /// libraries' assembly when this engine build baked it there, its Tier-1
    /// IL offered while the IL tier is on; consulted from its text
    /// otherwise.</summary>
    internal void InstallPrelude(bool fromBundle = true)
    {
        if (fromBundle && LibraryBundles.BakedPrelude is { } baked)
        {
            // A baked prelude executes no directives.
            SeedMetaTemplatesFromSource(Prelude.Source);
            LoadBundleCore(baked, bundleDir: null);
        }
        else
            ConsultStringInner(Prelude.Source, recordInHistory: false);
        MarkModuleNonDebuggable(Prelude.ModuleName);   // ADR-035
    }

    /// <summary>An engine whose prelude is consulted from its text, as when
    /// the libraries' assembly carries none.</summary>
    internal static PrologEngine WithConsultedPrelude()
    {
        var engine = new PrologEngine(consultPrelude: false);
        engine.InstallPrelude(fromBundle: false);
        return engine;
    }

    /// <summary>Loads a bundle into a fresh engine, using the bundle's baked
    /// prelude (produced by <c>shumway-link --exe</c> / <c>--stdlib</c>)
    /// when present so startup skips compiling the prelude. Falls back to
    /// consulting the prelude when the bundle doesn't carry one (older bundles
    /// or a link without <c>--stdlib</c>). The fast-startup entry point
    /// the generated <c>--exe</c> uses; the result is equivalent to
    /// <c>var e = new PrologEngine(); e.LoadBundle(bundle);</c>.</summary>
    public static PrologEngine FromBundle(Bundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        return LoadBundleBare(bundle, bundleDir: null);
    }

    /// <summary>ADR-035 — <see cref="FromBundle(Bundle)"/> for a host that wants the engine
    /// debuggable. Passing a non-null <paramref name="debug"/> turns debugging on before the
    /// bundle's modules are consulted — which is the only moment it can matter, since
    /// debuggability is decided when code is compiled — so the modules load debuggable and a
    /// module that still carries its source is shown from that embedded source. This is what
    /// the <c>shumway-link --dll</c> factory's <c>CreateEngine(debug: true)</c> calls; there
    /// is one debugger per process, so a second debuggable engine in the same process
    /// throws.</summary>
    public static PrologEngine FromBundle(Bundle bundle, Debugging.DebugOptions? debug)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        return LoadBundleBare(bundle, bundleDir: null, debug);
    }

    /// <summary>As <see cref="FromBundle(Bundle, Debugging.DebugOptions)"/>, with the
    /// program's arguments, the <c>argv</c> flag, set before the bundle's
    /// <c>:- initialization</c> goals run: what an executable's <c>Main</c>
    /// passes.</summary>
    public static PrologEngine FromBundle(Bundle bundle, Debugging.DebugOptions? debug,
        IReadOnlyList<string> argv)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(argv);
        return LoadBundleBare(bundle, bundleDir: null, debug, argv);
    }

    /// <summary>File-path overload of <see cref="FromBundle(Bundle)"/>.</summary>
    public static PrologEngine FromBundle(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return LoadBundleBare(BundleReader.ReadFromFile(path),
            System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)));
    }

    /// <summary>Debuggable file-path overload — see <see cref="FromBundle(Bundle,
    /// Debugging.DebugOptions)"/>.</summary>
    public static PrologEngine FromBundle(string path, Debugging.DebugOptions? debug)
    {
        ArgumentNullException.ThrowIfNull(path);
        return LoadBundleBare(BundleReader.ReadFromFile(path),
            System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)), debug);
    }

    private static PrologEngine LoadBundleBare(
        Bundle bundle, string? bundleDir, Debugging.DebugOptions? debug = null,
        IReadOnlyList<string>? argv = null)
    {
        var engine = new PrologEngine(consultPrelude: false);
        try { return LoadBundleBare(engine, bundle, bundleDir, debug, argv); }
        // halt/0 or an error in an initialization goal: the caller gets no engine.
        catch { engine.CloseStreams(); throw; }
    }

    private static PrologEngine LoadBundleBare(PrologEngine engine,
        Bundle bundle, string? bundleDir, Debugging.DebugOptions? debug, IReadOnlyList<string>? argv)
    {
        if (argv is not null) engine.Flags.Argv = argv;
        // ADR-035 — a host that asked for a debuggable engine gets the switch thrown before
        // any module is consulted (debuggability is a compile-time property), exactly as when
        // the host builds the engine by hand. The prelude below is consulted and marked
        // non-debuggable afterward, so it stays opaque either way; the bundle's own modules,
        // loaded by LoadBundleCore, compile debuggable and materialise their embedded source.
        Debugging.ChannelDebugSession? debugSession = null;
        bool waitForAttach = debug is { WaitForAttach: true };
        if (debug is not null)
        {
            // If a wait-for-attach was requested, DON'T let EnableDebugging block here — the
            // bundle's modules have not loaded yet, so the source the debugger needs is not
            // materialised or announced. Enable debug codegen now; wait after LoadBundleCore.
            var enableNow = waitForAttach
                ? new Debugging.DebugOptions
                {
                    SourceFiles = debug.SourceFiles,
                    LastCallOptimisation = debug.LastCallOptimisation,
                    WaitForAttach = false,
                    AttachTimeout = debug.AttachTimeout,
                }
                : debug;
            debugSession = engine.EnableDebugging(enableNow);
        }
        // The prelude must be present before the bundle's entries load — a
        // persisted-IL entry resolves its call targets / region-member aliases
        // against the prelude's functors at load, and the same prelude-then-
        // program order a normal `new PrologEngine(); LoadBundle()` uses keeps
        // that sound. When the bundle bakes the prelude (a Tier-0 --exe), it
        // supplies it as an entry, so we let LoadBundleCore install it; only
        // when no baked prelude is present do we consult it up front.
        bool bundleHasPrelude = false;
        foreach (var e in bundle.Entries)
            if (e.ModuleName == Prelude.ModuleName) { bundleHasPrelude = true; break; }
        if (!bundleHasPrelude)
            engine.InstallPrelude();
        else
        {
            // The baked prelude executes no directives — recover its
            // meta_predicate templates from the source constant so
            // predicate_property/2 reports them like a live engine.
            engine.SeedMetaTemplatesFromSource(Prelude.Source);
        }
        var initialization = new List<(Term Goal, string Module)>();
        engine.LoadBundleCore(bundle, bundleDir, initialization);
        engine.NoteHostBundle(bundle, bundleDir, bundleHasPrelude);
        // ADR-035 — the baked prelude is still the prelude: not the user's code,
        // never debuggable. Without this a debug-compiled program on a baked-
        // prelude engine (the browser's stdlib bundle, every --exe) steps into
        // permutation/2, and the prelude's re-compiled clauses take stop sites
        // attributed to the user's file. Marked after LoadBundleCore so the
        // module's clauses exist to resolve.
        if (bundleHasPrelude)
            engine.MarkModuleNonDebuggable(Prelude.ModuleName);

        // Now the bundle's modules are consulted (and their source materialised + announced),
        // so an attach-to-debug-from-the-first-goal launcher can safely wait for the debugger.
        if (waitForAttach && debugSession is not null)
            engine.WaitForDebuggerReady(debugSession, debug!.AttachTimeout);
        // The program's initialization goals, once a debugger that was to
        // attach has: a breakpoint in one of them is hit.
        foreach (var (goal, module) in initialization)
            engine.RunInitializationGoal(goal, module);
        return engine;
    }

    // The engine whose builtin made this one, for a query run inside it.
    private PrologEngine? _madeBy;

    /// <summary>Builds a peer <see cref="PrologEngine"/> sharing this engine's
    /// consulted modules and operator declarations. Used by meta-builtins like
    /// <c>findall/3</c> that need to enumerate every solution of a goal
    /// independently of the calling engine's choice-point stack.</summary>
    internal PrologEngine CreateSubEngine()
    {
        InstallAllPendingClauses(null);
        var sub = new PrologEngine { Out = Out, _madeBy = this, QueryMemoryLimit = QueryMemoryLimit };
        sub._directory.LimitAs(_directory);
        // Replace the sub-engine's default empty module set with deep copies
        // of ours so modifications in the sub-engine never bleed back.
        sub._modules.Clear();
        foreach (var (name, manifest) in _modules)
        {
            var copy = new ModuleManifest(name) { NamedOnly = manifest.NamedOnly, Linked = manifest.Linked };
            copy.Clauses.AddRange(manifest.Clauses);
            copy.ShippedClauses.AddRange(manifest.ShippedClauses);
            copy.PublicFunctors.UnionWith(manifest.PublicFunctors);
            copy.DynamicFunctors.UnionWith(manifest.DynamicFunctors);
            sub._modules[name] = copy;
        }
        // The copies of the facts kept as images claim their atoms in the
        // sub-engine (ADR-003): a change of its store outside a run.
        sub.HostChange(() =>
        {
            _dynStore.CopyInto(sub._dynStore);
            foreach (var (fid, clauses) in _dynStore.Slots)
                sub._dynStore[fid] = new List<Clause>(clauses);
        });
        foreach (var (fid, pred) in _dynamicPredicateCache)
            sub._dynamicPredicateCache[fid] = pred;
        // The sub-engine shares the parent's static program, so the
        // parent's compiled-static-predicate cache is valid
        // for it — pass it through so a meta-call's sub-engine query
        // doesn't recompile the whole program from scratch.
        foreach (var (fid, pred) in _staticPredicateCache)
            sub._staticPredicateCache[fid] = pred;
        return sub;
    }

    /// <summary>Snapshot of every module currently loaded into the engine.
    /// Useful for tests and tooling; the underlying objects are live and
    /// shouldn't be mutated directly.</summary>
    public IReadOnlyDictionary<string, ModuleManifest> Modules => _modules;

    /// <summary>every <c>:- mode</c> declaration the engine
    /// has consulted, aggregated across all modules into one
    /// <see cref="Shumway.Compiler.Modes.ModeTable"/>. Built fresh on
    /// each access so it always reflects the current module set. The
    /// Phase-3 specialised code generator reads this; tooling can call
    /// <see cref="Shumway.Compiler.Modes.ModeTable.Validate"/> to
    /// surface declarations on never-defined predicates.</summary>
    public Shumway.Compiler.Modes.ModeTable Modes
    {
        get
        {
            var table = new Shumway.Compiler.Modes.ModeTable();
            foreach (var manifest in _modules.Values)
                foreach (var declList in manifest.ModeDeclarations.Values)
                    foreach (var decl in declList)
                        table.Add(decl);
            return table;
        }
    }

    /// <summary>Functor ids the engine has clauses for — static
    /// (consulted source, in any module) or dynamic (declared
    /// <c>:- dynamic</c> or runtime-asserted). Used as the
    /// "defined predicates" input to
    /// <see cref="Shumway.Compiler.Modes.ModeTable.Validate"/>.</summary>
    public ISet<int> DefinedFunctors()
    {
        var set = new HashSet<int>();
        foreach (var manifest in _modules.Values)
            foreach (var clause in manifest.Clauses)
                if (TryExtractHead(clause, out string n, out int a))
                    set.Add(FunctorTable.Intern(
                        AtomTable.Intern(n, permanent: true).Id, a));
        foreach (int fid in _dynStore.Functors) set.Add(fid);
        foreach (int fid in _dynStore.ClauseFunctors) set.Add(fid);
        return set;
    }

    /// <summary>If the most recent <see cref="Query"/> / <see cref="QueryAll"/>
    /// invocation was terminated by <c>halt/0</c> or <c>halt/1</c>, this
    /// holds the exit code requested. <c>null</c> when no halt has fired.
    /// Reset to <c>null</c> at the start of each query.</summary>
    public int? LastHaltExitCode { get; internal set; }

    /// <summary>The parser operator table used by this engine. Reflects
    /// every <c>:- op(P, T, N)</c> directive consulted so far, including
    /// operators introduced by libraries (e.g. CLP(FD)'s <c>in</c>,
    /// <c>#=</c>). Exposed so renderers can produce reader-friendly
    /// output (<c>A in 6..9</c> rather than <c>in(A, ..(6, 9))</c>) for
    /// terms that mention library operators.</summary>
    public OperatorTable Operators => _operators;

    /// <summary>Adds an operator to the engine's parser table. Used by the
    /// runtime <c>op/3</c> builtin so user code can introduce operators
    /// that subsequent queries (and asserted clauses) will recognise.</summary>
    internal void DefineOperator(string name, int precedence, OperatorType type)
        => _operators.Define(name, precedence, type);

    /// <summary>Module name → the operators its consult defined. A `:- op`
    /// applies at parse time (<see cref="OperatorTable.OnDefine"/> fires); each
    /// <see cref="ConsultString"/> brackets a collection frame and, on exit,
    /// attributes the frame's operators to the module it committed. Feeds the
    /// separate-compilation tool so each module's <c>.shmo</c> carries its own
    /// operators — every object stays self-contained.</summary>
    internal readonly Dictionary<string, List<(string Name, int Precedence, OperatorType Type)>> _moduleOperators = new();

    private sealed class OpCollectFrame
    {
        public readonly List<(string Name, int Precedence, OperatorType Type)> Ops = new();
        public readonly List<ShmoFlagSetting> Flags = new();
        public string? Module;
    }

    // The set_prolog_flag/2 calls each module's consult made, in the order they ran.
    private readonly Dictionary<string, List<ShmoFlagSetting>> _moduleFlags = new();

    /// <summary>The <c>set_prolog_flag/2</c> calls that succeeded while a
    /// module's consult ran, in the order they ran (empty if none).</summary>
    internal IReadOnlyList<ShmoFlagSetting> ModuleFlags(string moduleName) =>
        _moduleFlags.TryGetValue(moduleName, out var l)
            ? l
            : System.Array.Empty<ShmoFlagSetting>();

    /// <summary>Whether a consult is collecting what its module defines.</summary>
    internal bool CollectingConsult => _opCollect.Count > 0;

    /// <summary>Records a <c>set_prolog_flag/2</c> the consult in progress ran
    /// (<paramref name="value"/> as <c>writeq</c> writes it), for the module its
    /// collection frame commits.</summary>
    internal void NoteConsultFlag(string flag, string value)
    {
        // A dialect library's load restores these when it ends: what it set
        // stays with it, and is no module's to carry.
        if (_loadingDialect is not null && DialectScopedFlags.Contains(flag)) return;
        if (_opCollect.Count > 0) _opCollect.Peek().Flags.Add(new ShmoFlagSetting(flag, value));
    }
    private readonly Stack<OpCollectFrame> _opCollect = new();

    /// <summary>The operators a module's consult defined (empty if none).</summary>
    internal IReadOnlyList<(string Name, int Precedence, OperatorType Type)> ModuleOperators(string moduleName) =>
        _moduleOperators.TryGetValue(moduleName, out var l)
            ? l
            : System.Array.Empty<(string, int, OperatorType)>();

    /// <summary>Start collecting operators defined during a consult (one frame
    /// per <see cref="ConsultString"/>, so nested <c>use_module</c> loads
    /// attribute to their own module).</summary>
    internal void PushOpCollection() => _opCollect.Push(new OpCollectFrame());

    /// <summary>Names the module the current collection frame will attribute
    /// its operators to (set when that module's clauses commit).</summary>
    internal void SetOpCollectionModule(string moduleName)
    {
        if (_opCollect.Count > 0) _opCollect.Peek().Module = moduleName;
    }

    /// <summary>Close the current collection frame, attributing its operators
    /// to the module it committed (deduplicated by name+fixity).</summary>
    internal void PopOpCollection()
    {
        if (_opCollect.Count == 0) return;
        var f = _opCollect.Pop();
        if (f.Module is not { } m) return;
        if (f.Flags.Count > 0)
        {
            if (!_moduleFlags.TryGetValue(m, out var flags)) _moduleFlags[m] = flags = new();
            flags.AddRange(f.Flags);
        }
        if (f.Ops.Count == 0) return;
        if (!_moduleOperators.TryGetValue(m, out var list))
            _moduleOperators[m] = list = new List<(string, int, OperatorType)>();
        foreach (var o in f.Ops)
        {
            list.RemoveAll(x => x.Name == o.Name && x.Type == o.Type);
            list.Add(o);
        }
    }

    /// <summary>Snapshot of every registered operator, as
    /// (Precedence, Type, Name) triples. Used by <c>current_op/3</c>
    /// to drive its backtracking enumeration.</summary>
    internal IEnumerable<(int Precedence, OperatorType Type, string Name)> EnumerateOperators()
        => _operators.Enumerate();

}
