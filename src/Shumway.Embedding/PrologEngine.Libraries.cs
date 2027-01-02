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
    /// <summary>Loads the CLP(FD) constraint library into this
    /// engine, making the finite-domain constraints — <c>#=</c>, <c>#\=</c>,
    /// <c>#&lt;</c>, <c>#&gt;</c>, <c>#=&lt;</c>, <c>#&gt;=</c>, <c>in</c>,
    /// <c>ins</c> — and their operators available to subsequently consulted
    /// source and queries. CLP(FD) is opt-in: an engine that never calls
    /// this carries none of the library's weight. Idempotent.</summary>
    public void UseClpfd() => UseLibraryIntoUser(LibraryBundles.Clpfd);

    /// <summary>Loads the CLP(R) constraint library into this
    /// engine, making linear-equality constraints over the reals available
    /// through the <c>{Constraint}</c> wrapper. CLP(R) is opt-in: an engine
    /// that never calls this carries none of the library's weight. Idempotent.
    ///
    /// <para>CLP(R) and CLP(FD) can share an engine — both declare their
    /// <c>verify_attributes/4</c> hook <c>:- multifile</c> — as long as no
    /// variable carries both libraries' constraints.</para></summary>
    public void UseClpr() => UseLibraryIntoUser(LibraryBundles.Clpr);

    /// <summary>Loads the coroutining library into this engine:
    /// <c>freeze/2</c>, <c>frozen/2</c> and the <c>dif/2</c> disequality
    /// constraint. Opt-in like the CLP libraries, and built on the same
    /// multifile <c>verify_attributes/4</c> hook, so it coexists with
    /// CLP(FD)/CLP(R) on one engine. Idempotent.</summary>
    public void UseCoroutining() => UseLibraryIntoUser(LibraryBundles.Coroutining);

    /// <summary>Loads the reified-conditions library into this engine:
    /// <c>if_/3</c>, <c>(=)/3</c>, <c>dif/3</c>, <c>tfilter/3</c> and their
    /// family, which choose between branches by a truth value instead of by
    /// success, so a decided condition leaves no choice point. Loads the
    /// coroutining library too (an undecided condition answers with
    /// <c>dif/2</c>). Idempotent.</summary>
    public void UseReif() => UseLibraryIntoUser(LibraryBundles.Reif);

    // The engine's own libraries load from bundles baked at build time
    // (Shumway.Libraries), one path on every target; a loaded library is
    // recorded so a repeated request (UseClpfd after use_module, a
    // dependency importing it again) does not load it twice.
    private readonly HashSet<string> _loadedEngineLibraries = new();

    // What the network libraries keep behind the terms they give out: server and UDP
    // sockets, TLS contexts. No managed reference may live in a heap cell.
    private readonly Dictionary<int, object> _netObjects = new();
    private int _nextNetObjectId;

    internal int AddNetObject(object entry)
    {
        int id = ++_nextNetObjectId;
        _netObjects[id] = entry;
        return id;
    }

    internal object? NetObject(int id) => _netObjects.TryGetValue(id, out object? entry) ? entry : null;

    internal void RemoveNetObject(int id) => _netObjects.Remove(id);

    /// <summary>Loads one of the engine's own libraries by name, as a
    /// bundle that calls it asks, with its exports imported into
    /// <c>user</c>: the bundle's top-level code calls them bare.</summary>
    internal void UseEngineLibrary(string name)
    {
        if (!LibraryBundles.IsEngineLibrary(name))
            throw new System.IO.InvalidDataException(
                $"Bundle: needs the engine library '{name}', which this Shumway does not have.");
        UseLibraryIntoUser(name);
    }

    /// <summary>The host's and the top level's way in: the library loaded and,
    /// when it is an export-qualified module (ADR-038, second amendment), its
    /// exports imported into <c>user</c>, as <c>use_module(library(X))</c>
    /// does for a program. A legacy library has nothing to import.</summary>
    private void UseLibraryIntoUser(string name)
    {
        RecordingImport(() => UseModuleDirectiveText(new CompoundTerm("library", new Term[] { new AtomTerm(name) }), null), () =>
        {
            UseLibrary(name);
            if (_modules.TryGetValue(name, out var manifest) && manifest.IsExportQualified)
                ImportAllExportsIntoUser(name);
        });
        if (name == LibraryBundles.Arity) KeepProgramNamesFromArityLibrary();
    }

    /// <summary>ADR-040 (Arity amendment): a name the program defines
    /// public or dynamic is the program's, so <c>user</c> stops importing
    /// library(arity_compat)'s predicate of that name. An import comes before
    /// a public, which is how the library hides a builtin and why its hold on
    /// a program's name has to be let go. <paramref name="publics"/> are those
    /// of text being consulted, not in a manifest yet.</summary>
    internal void KeepProgramNamesFromArityLibrary(ICollection<int>? publics = null)
    {
        if (!_loadedEngineLibraries.Contains(LibraryBundles.Arity)) return;
        if (!_modules.TryGetValue(DefaultModuleName, out ModuleManifest? user)
            || !_modules.TryGetValue(LibraryBundles.Arity, out ModuleManifest? library))
            return;
        List<int>? taken = null;
        foreach (int fid in library.ExportFunctors)
            if (user.Imports.TryGetValue(fid, out string? source) && source == LibraryBundles.Arity
                && ProgramKeepsArityName(fid, publics))
                (taken ??= new List<int>()).Add(fid);
        if (taken is null) return;
        foreach (int fid in taken) user.Imports.Remove(fid);
        InvalidatePersistent();
    }

    internal bool ProgramKeepsArityName(int fid, ICollection<int>? publics)
    {
        if (publics is not null && publics.Contains(fid)) return true;
        if (_dynStore.IsDynamic(fid)) return true;
        foreach (var (name, manifest) in _modules)
            if (name != Prelude.ModuleName && !LibraryBundles.IsEngineLibrary(name)
                && manifest.PublicFunctors.Contains(fid))
                return true;
        return false;
    }

    /// <summary>The engine libraries loaded so far, in a fixed order.</summary>
    internal IEnumerable<string> LoadedEngineLibraries
        => LibraryBundles.Names.Where(_loadedEngineLibraries.Contains);

    private void UseLibrary(string name)
    {
        if (!_loadedEngineLibraries.Add(name)) return;
        LoadBundleLinkingLive(() =>
        {
            LoadBundleCore(LibraryBundles.Get(name), bundleDir: null);
            SeedMetaTemplatesFromSource(LibraryBundles.SourceOf(name));
            MarkModuleNonDebuggable(name);   // ADR-035 — a library, not the user's code
        });
    }

    /// <summary>Runs <paramref name="load"/>, which loads bundles. Loaded by a
    /// running goal, what they define is linked into that goal's code now, as
    /// a mid-query consult of a source links what it defines: the rest of the
    /// query calls it. A notebook's server is one query, so without this a
    /// library a cell imported from a bundle was never callable.</summary>
    internal void LoadBundleLinkingLive(Action load)
    {
        var before = _liveConsultEngine is null
            ? null : new HashSet<int>(_precompiledStaticPredicates.Keys);
        // The bundles' initialization goals run in that goal, so they wait
        // for what the bundles define to be linked into it.
        List<(Term Goal, string Module)>? initialization = null;
        var outer = _deferredBundleInitialization;
        if (before is not null) _deferredBundleInitialization = initialization = new();
        var staleBefore = before is not null ? new HashSet<int>(_productStaleDynamicFids) : null;
        var pendingBefore = before is not null ? PendingClauseFunctors() : null;
        try { load(); }
        finally { _deferredBundleInitialization = outer; }
        // An attach that only declared modules left the layout to the goal it
        // runs in (ADR-075): the goal adopts what it declared, or the program
        // is laid out again.
        bool declaredOnly = _attachDeclaredOnly;
        _attachDeclaredOnly = false;
        if (_liveConsultEngine is { } live && before is not null)
        {
            var declared = declaredOnly
                ? new Dictionary<int, (int Addr, Shumway.Compiler.Wam.CompiledPredicate Pred)>() : null;
            EnsureLiveDynamicTrampolines(live, declared);
            if (declaredOnly) PlaceAttachStubsFirst(live, pendingBefore!);
            // A bundle's clauses for a dynamic the goal already dispatches
            // (another bundle's, or the program's) went to the store only; the
            // goal's view takes them here, as at the end of a source consult.
            ReconcileEngineDynamicView(live);
            if (declaredOnly)
            {
                if (AdoptDeclaredDynamics(live, declared!, staleBefore!, pendingBefore!) is { } why)
                {
                    if (LoadProfEnabled) ProfProductDrop("attach not kept: " + why);
                }
                else declaredOnly = false;
            }
            var linked = LinkLoadedPredicatesLive(live, _precompiledStaticPredicates
                .Where(kv => !before.Contains(kv.Key)).Select(kv => kv.Value).ToList());
            // The bundle's wasm module binds to where its predicates are
            // linked: here, for the goal that loaded it.
            if (linked is not null && IlPromotion.PendingWasmModules.Count > 0)
                IlPromotion.Wasm?.InstallPendingBundlesLive(this, linked);
        }
        if (declaredOnly)
        {
            _staticLink = null;
            InvalidatePersistent();
        }
        if (initialization is not null)
            foreach (var (goal, module) in initialization)
                RunInitializationGoal(goal, module);
    }

    // Compatibility libraries loaded on demand by use_module(library(Name)),
    // tracked so a repeated import (or a program that imports the same library
    // as one of its dependencies) does not re-consult and trip the
    // public-predicate uniqueness check.
    private readonly HashSet<string> _loadedCompatLibraries = new();

    /// <summary>Loads a built-in Scryer/Trealla compatibility library by name
    /// (see <see cref="CompatLibraries"/>), idempotently. Returns <c>true</c>
    /// if <paramref name="name"/> is a known compatibility library (whether it
    /// carries Prolog source or is a prelude-covered no-op), <c>false</c> for
    /// an unknown library name.</summary>
    // ADR-040 — the preferred dialect for resolving an ambiguous library name.
    // null = auto (no preference); coexistence still works because the registry
    // falls back to every pack, so a name unique to one dialect always resolves.
    private string? _activeLibraryDialect;

    /// <summary>Selects the preferred dialect (<c>scryer</c>, <c>swi</c>, …) for
    /// resolving a <c>use_module(library(X))</c> whose name two dialects both
    /// provide (ADR-040 explicit selection). Does not restrict loading: a library
    /// unique to another dialect still resolves (coexistence is the default), so
    /// a Scryer <c>clpz</c> and an SWI <c>http</c> load together regardless. Also
    /// settable from Prolog with <c>set_prolog_flag(library_dialect, swi)</c>.</summary>
    public void SetLibraryDialect(string dialect)
    {
        if (!DialectRegistry.IsKnownDialect(dialect))
            throw new System.ArgumentException($"unknown library dialect '{dialect}'");
        _activeLibraryDialect = dialect;
    }

    /// <summary>The active library dialect, or null for auto. Read by the
    /// <c>library_dialect</c> prolog flag.</summary>
    internal string? ActiveLibraryDialect => _activeLibraryDialect;

    // ADR-040 D5.2 — a search directory tagged with the dialect its libraries
    // are written in. Resolving library(X) from a tagged dir loads X (and its
    // pack-resolved dependency subtree) in that dialect, parsed with the
    // dialect's double_quotes. Keyed by normalised full directory path.
    private System.Collections.Generic.Dictionary<string, string>? _libraryDirDialect;

    /// <summary>Adds <paramref name="path"/> to the library search path and tags
    /// it with a dialect (ADR-040 D5.2): a <c>use_module(library(X))</c> that
    /// resolves <c>X</c> from here loads it in <paramref name="dialect"/> — the
    /// dir's dialect becomes active (name resolution + double_quotes) for that
    /// load. Pointing <c>-L</c> at a Scryer checkout as <c>scryer</c> and an SWI
    /// one as <c>swi</c> lets both systems' libraries load, each correctly.</summary>
    public void AddLibraryDirectory(string path, string dialect)
    {
        if (!DialectRegistry.IsKnownDialect(dialect))
            throw new System.ArgumentException($"unknown library dialect '{dialect}'");
        AddLibraryDirectory(path);
        string full;
        try { full = _directory.FullPath(path); } catch { full = path; }
        (_libraryDirDialect ??= new(System.StringComparer.OrdinalIgnoreCase))[full] = dialect;
        // Trealla surfaces BUILTIN-level names (limit/2, load_text/2) that its
        // programs use without importing anything, so mounting a trealla tree
        // loads the (tiny) shim eagerly — the lazy WithDialect trigger only
        // fires when a library file actually loads. The scryer/swi shims stay
        // lazy: their names all arrive via imports.
        if (dialect == TreallaShim.LibraryName) EnsureTreallaShim();
    }

    // The dialect a resolved library path belongs to (its directory's tag), or
    // null when no ancestor directory is tagged. Walks up so a subdirectory
    // library (library(dcg/basics) → <tagged>/dcg/basics.pl) inherits the
    // tagged root's dialect.
    internal string? DialectForResolvedPath(string resolvedPath)
    {
        if (_libraryDirDialect is null) return null;
        string? dir = System.IO.Path.GetDirectoryName(resolvedPath);
        while (dir is not null)
        {
            string full = dir;
            try { full = System.IO.Path.GetFullPath(dir); } catch { /* use as-is */ }
            if (_libraryDirDialect.TryGetValue(full, out string? d)) return d;
            dir = System.IO.Path.GetDirectoryName(dir);
        }
        return null;
    }

    // ADR-040 — true once any module with a non-null dialect has been loaded. The
    // fast exit for an all-Shumway engine: the dialect-sensitive builtin path is a
    // no-op, so a strict program keeps ISO behaviour at zero cost.
    private bool _anyDialectedModule;
    internal void NoteDialectedModule(string module)
    {
        _anyDialectedModule = true;
        Shumway.Builtins.DialectedModules.Note(module);
    }

    // Sorted snapshot of the current query's predicate addresses, rebuilt when
    // the address map changes (once per query setup). Binary-searched to map a
    // code address back to its predicate.
    private int[]? _sortedPredAddrs;
    private object? _sortedPredAddrsFor;
    private int _sortedPredAddrsCount;

    /// <summary>ADR-040 — the source dialect of the nearest caller (the running
    /// goal, else an ancestor on the call-return chain) that lives in a dialected
    /// module, or null. Only meaningful cost when a dialect-sensitive builtin is
    /// on its would-raise path.</summary>
    internal string? CallerDialect(Activation engine)
    {
        if (!_anyDialectedModule || PredicatesByAddressOf(engine) is not { } map) return null;
        string? d = DialectAtAddress(map, RunningAddress(engine, map));
        if (d is not null) return d;
        foreach (int addr in engine.EnumerateCallReturnAddresses())
        {
            d = DialectAtAddress(map, addr);
            if (d is not null) return d;
        }
        return null;
    }

    /// <summary>The dialect of the module whose predicate holds <paramref name="addr"/>; null
    /// for none, and for a dynamic clause added while queries ran, whose module goes unsaid:
    /// its caller's decides (<see cref="PastPredicate"/>).</summary>
    private string? DialectAtAddress(
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> map, int addr)
    {
        if (Activation.IsResumeMarker(addr))
            return DialectOfPredicate(Activation.DecodeResumeMarker(addr).FunctorId);
        // A running query's map grows when code is linked into it (a consult in the query).
        if (!ReferenceEquals(_sortedPredAddrsFor, map) || _sortedPredAddrsCount != map.Count)
        {
            _sortedPredAddrs = System.Linq.Enumerable.ToArray(map.Keys);
            System.Array.Sort(_sortedPredAddrs);
            _sortedPredAddrsFor = map;
            _sortedPredAddrsCount = map.Count;
        }
        int[] keys = _sortedPredAddrs!;
        int idx = System.Array.BinarySearch(keys, addr);
        if (idx < 0) idx = ~idx - 1;   // nearest entry at or below addr
        if (idx < 0) return null;
        var pred = map[keys[idx]];
        if (PastPredicate(pred, keys[idx], addr)) return null;
        return DialectOfPredicate(pred.FunctorId);
    }

    private string? DialectOfPredicate(int fid)
    {
        var (atomId, _) = Shumway.Core.FunctorTable.Lookup(fid);
        string name = Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "";
        int dollar = name.IndexOf('$');
        if (dollar <= 0) return null;   // bare-global (not Module$name-mangled)
        string module = name.Substring(0, dollar);
        return _modules.TryGetValue(module, out var m) ? m.Dialect : null;
    }

    /// <summary>Whether the caller's module was loaded as <paramref name="dialect"/>.
    /// Used by dialect-sensitive builtins (<see cref="Shumway.Builtins.IDialectAwareHost"/>).</summary>
    public bool CallerModuleHasDialect(Activation engine, string dialect)
        => CallerDialect(engine) == dialect;

    // Runs <paramref name="body"/> with <paramref name="dialect"/> active — its
    // name resolution preferred and its double_quotes in force — restoring both
    // after. The subtree a library pulls in inherits the dialect for the load.
    /// <summary>Runs <paramref name="body"/> as if loading a library of
    /// <paramref name="dialect"/>: its <c>double_quotes</c>, its parsing
    /// leniencies and its operators apply for the duration and are restored
    /// after (ADR-040). Consulting the source of a Scryer or SWI library is the
    /// case this exists for outside the loader — the text means what its own
    /// system says it means, and reading it as ISO gets it wrong.
    ///
    /// <para>An unknown or empty dialect runs <paramref name="body"/> plainly,
    /// so a caller need not check first.</para></summary>
    public T WithLibraryDialect<T>(string? dialect, System.Func<T> body)
        // The ! is for net48, whose IsNullOrEmpty lacks the NotNullWhen flow
        // annotation the modern compiler reasons from.
        => string.IsNullOrEmpty(dialect) || !DialectRegistry.IsKnownDialect(dialect!)
            ? body()
            : WithDialect(dialect!, body);

    // The dialect of the library load in progress, if any. Not the
    // library_dialect preference, which a user sets for good.
    private string? _loadingDialect;

    /// <summary>The dialect of the library load in progress, or null.</summary>
    internal string? LoadingDialect => _loadingDialect;

    /// <summary>The flags a dialect library's load saves and restores (see
    /// <see cref="WithDialect{T}"/>): what the library sets of them stays with
    /// it.</summary>
    internal static readonly HashSet<string> DialectScopedFlags =
        new(System.StringComparer.Ordinal) { "double_quotes", "lenient_escapes", "discontiguous_check" };

    private T WithDialect<T>(string dialect, System.Func<T> body)
    {
        string? savedDialect = _activeLibraryDialect;
        string? savedLoading = _loadingDialect;
        _loadingDialect = dialect;
        var savedDq = Flags.DoubleQuotes;
        bool savedSep = Flags.DigitSeparators;
        _activeLibraryDialect = dialect;
        Flags.DoubleQuotes = DialectRegistry.DoubleQuotesOf(dialect);
        // SWI sources use digit-group separators (10_000) and bare operator
        // atoms in operand positions (`… as volatile`); scoped to the load so
        // ISO strictness holds everywhere else.
        bool savedLenientOps = Flags.LenientBareOperatorOperands;
        bool savedLenientQuote = Flags.LenientQuoteCharLiteral;
        bool savedLenientArgs = Flags.LenientArgumentPriority;
        bool savedLenientEsc = Flags.LenientEscapes;
        string savedDisc = Flags.DiscontiguousCheck;
        // SWI-only operators, scoped like the flags: `as` (dynamic/table
        // decorations) would otherwise break user programs that use `as` as a
        // predicate or DCG-nonterminal head. Save prior definitions so nested
        // swi loads restore correctly and a user-defined `as` op survives.
        bool swiOps = dialect == SwiShim.LibraryName;
        bool treallaOps = dialect == TreallaShim.LibraryName;
        bool hadAs = Operators.TryGetInfix("as", out int asPrec, out var asType);
        bool hadTl = Operators.TryGetPrefix("thread_local", out int tlPrec, out var tlType);
        // Trealla-only operators, scoped like SWI's: the ? / ++ / -- / @
        // mode-annotation prefixes its `:- help(f(?term, ...), ...)` doc
        // directives use on every library predicate.
        bool hadQm = Operators.TryGetPrefix("?", out int qmPrec, out var qmType);
        bool hadPp = Operators.TryGetPrefix("++", out int ppPrec, out var ppType);
        bool hadMm = Operators.TryGetPrefix("--", out int mmPrec, out var mmType);
        bool hadAt = Operators.TryGetPrefix("@", out int atPrec, out var atType);
        bool hadPc = Operators.TryGetPrefix(":", out int pcPrec, out var pcType);
        // Any dialect-tagged tree load accepts scattered clauses with a
        // warning — third-party sources use the literate style; the strict
        // default stays for native consults.
        if (dialect is not null) Flags.DiscontiguousCheck = "warning";
        if (treallaOps)
        {
            Operators.Define("?", 500, Shumway.Compiler.Parsing.OperatorType.Fx);
            Operators.Define("++", 100, Shumway.Compiler.Parsing.OperatorType.Fy);
            Operators.Define("--", 100, Shumway.Compiler.Parsing.OperatorType.Fy);
            Operators.Define("@", 100, Shumway.Compiler.Parsing.OperatorType.Fy);
            // Prefix `:` for their `:callable` mode annotations — a
            // separate entry from the infix `:` module qualifier at 200,
            // which stays untouched (the module-arc invariant).
            Operators.Define(":", 200, Shumway.Compiler.Parsing.OperatorType.Fy);
        }
        if (dialect == SwiShim.LibraryName)
        {
            Flags.DigitSeparators = true;
            Flags.LenientBareOperatorOperands = true;
            Flags.LenientQuoteCharLiteral = true;
            Flags.LenientArgumentPriority = true;
            Flags.LenientEscapes = true;
            Operators.Define("as", 700, Shumway.Compiler.Parsing.OperatorType.Xfx);
            Operators.Define("thread_local", 1150, Shumway.Compiler.Parsing.OperatorType.Fx);
        }
        // ADR-040 — loading an SWI-dialect module auto-loads the SWI compat shim
        // (nb_setarg, copy_term_nat, …) so the module's system-predicate uses
        // resolve, exactly as SWI's own system predicates are always present.
        if (dialect == SwiShim.LibraryName) EnsureSwiShim();
        // The scryer analogue: emulations of the Rust-VM '$...' natives.
        if (dialect == "scryer") EnsureScryerShim();
        // The trealla analogue (its libraries are pure Prolog; the shim is tiny).
        if (dialect == TreallaShim.LibraryName) EnsureTreallaShim();
        try { return body(); }
        finally
        {
            _activeLibraryDialect = savedDialect;
            _loadingDialect = savedLoading;
            Flags.DoubleQuotes = savedDq;
            Flags.DigitSeparators = savedSep;
            Flags.LenientBareOperatorOperands = savedLenientOps;
            Flags.LenientQuoteCharLiteral = savedLenientQuote;
            Flags.LenientArgumentPriority = savedLenientArgs;
            Flags.LenientEscapes = savedLenientEsc;
            Flags.DiscontiguousCheck = savedDisc;
            if (treallaOps)
            {
                Operators.Define("?", hadQm ? qmPrec : 0,
                    hadQm ? qmType : Shumway.Compiler.Parsing.OperatorType.Fx);
                Operators.Define("++", hadPp ? ppPrec : 0,
                    hadPp ? ppType : Shumway.Compiler.Parsing.OperatorType.Fy);
                Operators.Define("--", hadMm ? mmPrec : 0,
                    hadMm ? mmType : Shumway.Compiler.Parsing.OperatorType.Fy);
                Operators.Define("@", hadAt ? atPrec : 0,
                    hadAt ? atType : Shumway.Compiler.Parsing.OperatorType.Fy);
                Operators.Define(":", hadPc ? pcPrec : 0,
                    hadPc ? pcType : Shumway.Compiler.Parsing.OperatorType.Fy);
            }
            if (swiOps)
            {
                Operators.Define("as", hadAs ? asPrec : 0,
                    hadAs ? asType : Shumway.Compiler.Parsing.OperatorType.Xfx);
                Operators.Define("thread_local", hadTl ? tlPrec : 0,
                    hadTl ? tlType : Shumway.Compiler.Parsing.OperatorType.Fx);
            }
        }
    }

    // ADR-040 — libraries whose SWI-shipped version depends on a system predicate
    // Shumway does not provide (the marker), so loading it would break at runtime,
    // and for which Shumway ships a complete native equivalent. The name is the
    // candidacy gate: only these names trigger the marker scan. If a resolved file
    // named like a candidate contains its marker, the load is discarded and the
    // native equivalent is used (use_module is a no-op); a user's own same-named
    // library without the marker loads normally. Value = a distinctive substring
    // (a call to the unsupported system predicate) sought in a first-pass read.
    private static readonly Dictionary<string, string[]> NativeOverrideMarkers =
        new(StringComparer.Ordinal)
        {
            // library(when): SWI's when.pl dispatches conditions through
            // '$eval_when_condition'/2, a kernel helper we lack; Shumway ships its
            // own coroutining when/2.
            ["when"] = new[] { "$eval_when_condition", "library(atts)" },
            // library(arithmetic): user-defined evaluable functions ride SWI's
            // global goal_expansion + module introspection (import_module,
            // imported_from). On Shumway that hook mis-expands every later
            // consult's arithmetic — a poison pill — and the feature itself
            // (user evaluables) is unsupported. The shim stubs
            // arithmetic_function/1 (accepted, unregistered) and
            // arithmetic_expression_value/2 (builtin evaluation).
            ["arithmetic"] = new[] { "math_goal_expansion" },
            // library(listing): Shumway ships listing/0,1 + portray_clause/1,2
            // natively; SWI's listing.pl needs dicts (`_{}`) + settings and
            // would shadow ours. do_portray_clause is its internal renderer.
            ["listing"] = new[] { "do_portray_clause" },
            // library(prolog_stack): prints the SWI VM backtrace via
            // prolog_frame_attribute — no such VM here; the shim's backtrace/1
            // no-op is the equivalent surface (debug.pl autoloads only that).
            ["prolog_stack"] = new[] { "prolog_frame_attribute" },
            // Scryer library(format): its rendering core (format_args_cells)
            // reaches builtins:parse_write_options via charsio — bootstrap
            // internals we don't provide. The scryer pack's own Format shim
            // (the one every engine without a Scryer tree already uses) is the
            // equivalent surface.
            ["format"] = new[] { "format_args_cells", "library(pio)" },
            // Trealla library(builtins): its auto-load base wraps dozens of C
            // natives ($load_ops, $bb_*, ...); the engine is that layer.
            // Scryer's redefines the ISO builtins over its VM's internals
            // (non_counted_backtracking is its VM's own operator).
            ["builtins"] = new[] { "$load_ops", "non_counted_backtracking" },
            // Trealla library(atts): get_atts/put_atts are C builtins there;
            // Shumway ships its own atts (CompatLibraries) over the native
            // attribute-list primitives.
            ["atts"] = new[] { "user:goal_expansion(get_atts" },
            // Trealla library(iso_ext): rides $register_cleanup/$call_cleanup/
            // $countall C natives; setup_call_cleanup & co are native here.
            ["iso_ext"] = new[] { "$register_cleanup" },
            // Trealla library(charsio): rides $char_type/$get_chars natives;
            // the engine's charsio surface is builtin. Not $char_type as the
            // marker: Scryer's charsio.pl calls it too, and loads as it is
            // (the scryer shim provides it), read_from_chars/2 & co included.
            ["charsio"] = new[] { "$get_chars" },
            // Trealla library(error): rides $first_non_octet; must_be/can_be
            // are native + prelude.
            ["error"] = new[] { "$first_non_octet" },
            // Any tree's atts-based freeze/when/dif (Trealla's and Scryer's
            // are both Triska's code): the engine's native coroutining is
            // the certified implementation of all three, and the atts-based
            // ones ride hook subtleties of their home VM (R10 measured the
            // regressions: the whole dif family flipped when the mounted
            // tree's versions shadowed ours).
            ["freeze"] = new[] { "library(atts)" },
            ["dif"] = new[] { "library(atts)" },
            // Scryer library(time): wraps the '$cpu_now' native. Shumway's
            // native time/1 and sleep/1 are already bare-global; the file's
            // versions would shadow them with broken ones.
            ["time"] = new[] { "$cpu_now" },
        };

    /// <summary>True when <paramref name="name"/> is a native-override candidate
    /// and the resolved file at <paramref name="path"/> carries the candidate's
    /// marker — meaning it is the (unsupportable) SWI version, so the load should
    /// be discarded in favour of Shumway's native equivalent. A non-candidate name
    /// short-circuits without touching the file.
    ///
    /// <para>A compiled form has no text to look in, so a <c>.shum</c> is judged
    /// by the library's source wherever it sits on the path (a collection keeps
    /// its bundles at its root and its sources under it). Judged by the bundle,
    /// a library compiled before it was known to be replaced would load in place
    /// of the engine's own.</para></summary>
    private bool ShouldUseNativeOverride(string name, string path)
    {
        if (!NativeOverrideMarkers.TryGetValue(name, out string[]? markers)) return false;
        if (!path.EndsWith(".shum", StringComparison.OrdinalIgnoreCase))
            return CarriesMarker(path, markers);
        foreach (string dir in EnumerateLibraryDirs())
        {
            string source = System.IO.Path.Combine(dir, name + ".pl");
            if (System.IO.File.Exists(source) && CarriesMarker(source, markers)) return true;
        }
        return false;
    }

    /// <summary>True when the engine replaces the library whose source is
    /// <paramref name="sourcePath"/> with its own: one of the engine's libraries,
    /// which <c>use_module</c> loads before it looks at any file, or an ADR-040
    /// override whose marker the file carries. Loading it gives the engine's
    /// version, so a host has nothing to compile for it.</summary>
    public static bool ProvidesLibraryNatively(string name, string sourcePath)
        => LibraryBundles.IsEngineLibrary(name)
           || (NativeOverrideMarkers.TryGetValue(name, out string[]? markers)
               && CarriesMarker(sourcePath, markers));

    private static bool CarriesMarker(string path, string[] markers)
    {
        try
        {
            string text = System.IO.File.ReadAllText(path);
            foreach (string marker in markers)
                if (text.Contains(marker, StringComparison.Ordinal)) return true;
            return false;
        }
        catch { return false; }   // unreadable → fall through and load it
    }

    /// <summary>Ensures Shumway's native equivalent of an overridden library is
    /// loaded (called when the SWI file is discarded), so the predicates the
    /// program expects are present. Returns the name of an export-qualified
    /// module when the native equivalent carries importer-facing wrappers
    /// (atts; trealla's freeze), else null (bare-global surface).</summary>
    private string? LoadNativeOverride(string name)
    {
        switch (name)
        {
            case "when": UseCoroutining(); break;        // our coroutining when/2
            case "arithmetic": EnsureSwiShim(); break;   // shim stubs (see marker note)
            case "listing": break;                       // native listing/portray_clause builtins
            case "prolog_stack": EnsureSwiShim(); break; // shim backtrace/1 no-op
            case "format": UseCompatLibrary("format"); break;   // scryer pack Format shim
            case "builtins": break;                      // the engine is the builtins layer
            case "atts": UseCompatLibrary("atts"); break;
            case "iso_ext": break;                       // native setup_call_cleanup & co
            case "charsio": break;                       // builtin charsio surface
            case "error": break;                         // native must_be/can_be
            case "freeze":
                UseCoroutining();
                // Trealla's frozen/2 answers 'freeze:freeze(Var, Goal)' — a
                // re-establishing, module-qualified goal — where the engine's
                // (SICStus-style) frozen/2 answers the bare goal. Their
                // programs pattern-match that shape, so a trealla-dialect
                // resolution of library(freeze) serves a wrapper module whose
                // frozen/2 speaks their format; freeze/2 itself stays the
                // native bare-global (not exported — no delegation loop).
                if (_activeLibraryDialect == "trealla")
                {
                    if (_loadedCompatLibraries.Add("trealla_freeze"))
                        ConsultStringInner(TreallaFreezeShim, recordInHistory: false, librarySource: true);
                    return "trealla_freeze";
                }
                break;
            case "dif": UseCoroutining(); break;
            case "time": break;                          // native time/1 + sleep/1 serve
        }
        return null;
    }

    private bool _treallaShimLoaded;

    /// <summary>Consults the Trealla compat shim once — triggered when a
    /// trealla-dialect library loads (<see cref="WithDialect"/>).</summary>
    internal void EnsureTreallaShim()
    {
        if (_treallaShimLoaded) return;
        _treallaShimLoaded = true;
        var savedDq = Flags.DoubleQuotes;
        Flags.DoubleQuotes = DialectRegistry.DoubleQuotesOf(TreallaShim.LibraryName);
        try { ConsultStringInner(TreallaShim.Source, recordInHistory: false, librarySource: true); }
        finally { Flags.DoubleQuotes = savedDq; }
    }

    private bool _swiShimLoaded;

    /// <summary>Consults the SWI compat shim once. Triggered automatically when an
    /// SWI-dialect module loads (<see cref="WithDialect"/>) and explicitly by
    /// <c>use_module(library(swi))</c>.</summary>
    internal void EnsureSwiShim()
    {
        if (_swiShimLoaded) return;
        _swiShimLoaded = true;
        SwiShim.RegisterAttrUnifyHookBridge(this);
        var savedDq = Flags.DoubleQuotes;
        Flags.DoubleQuotes = DialectRegistry.DoubleQuotesOf(SwiShim.LibraryName);
        try { ConsultStringInner(SwiShim.Source, recordInHistory: false, librarySource: true); }
        finally { Flags.DoubleQuotes = savedDq; }
    }

    // Sequence for the per-consult early-hook hidden modules (ConsultPipeline);
    // nested library consults each need a distinct name.
    internal int _earlyHookSeq;

    private bool _scryerShimLoaded;

    /// <summary>Consults the Scryer compat shim once — bare-global emulations of
    /// the Rust-VM <c>'$...'</c> natives Scryer libraries bottom out in (random,
    /// files, os, charsio's char_type, crypto's random bytes) plus builtins.pl
    /// helpers. Triggered automatically when a scryer-dialect module is
    /// loaded.</summary>
    internal void EnsureScryerShim()
    {
        if (_scryerShimLoaded) return;
        _scryerShimLoaded = true;
        ConsultStringInner(ScryerShim.Source, recordInHistory: false, librarySource: true);
    }

    // The trealla-dialect frozen/2 wrapper (see LoadNativeOverride "freeze").
    // The goals come from the native frozen/2, which gives each one as a
    // coroutining:freeze(X, M:G) goal; Trealla's answer holds them as they
    // were written, under one freeze. The freeze: module prefix in the
    // answer is data (their format), never called here.
    private const string TreallaFreezeShim = """
        :- module(trealla_freeze, [frozen/2]).
        frozen(X, G) :-
            (   var(X), get_attr(X, coroutining, frozen(_)) ->
                coroutining:frozen(X, G0),
                '$trl_frozen_goals'(G0, G1),
                G = freeze:freeze(X, G1)
            ;   G = true
            ).
        '$trl_frozen_goals'((A, B), (A1, B1)) :-
            !, '$trl_frozen_goals'(A, A1), '$trl_frozen_goals'(B, B1).
        '$trl_frozen_goals'(coroutining:freeze(_, user:G), G) :- !.
        '$trl_frozen_goals'(coroutining:freeze(_, G), G) :- !.
        '$trl_frozen_goals'(G, G).
        """;

    internal bool UseCompatLibrary(string name)
    {
        // Explicit `use_module(library(swi))` — load the SWI compat shim (like
        // SWI's own library(sicstus)). Routes through the same one-shot loader
        // the swi-dialect auto-load uses.
        if (name == SwiShim.LibraryName) { EnsureSwiShim(); return true; }
        if (!DialectRegistry.TryResolve(_activeLibraryDialect, name,
                out string source, out var doubleQuotes, out _))
            return false;
        // recordInHistory:false — the importing program's own source (which
        // carries the use_module directive) is what SaveState replays; the
        // directive re-loads the library on restore, so recording the library
        // body too would double-consult it (and trip public uniqueness).
        if (_loadedCompatLibraries.Add(name) && source.Length > 0)
        {
            // ADR-040 Component 4 — parse the shim with its dialect's
            // double_quotes (Scryer = chars, SWI = codes), then restore, so two
            // dialects' libraries parse correctly in the same engine.
            var savedDq = Flags.DoubleQuotes;
            Flags.DoubleQuotes = doubleQuotes;
            try { ConsultStringInner(source, recordInHistory: false, librarySource: true); }
            finally { Flags.DoubleQuotes = savedDq; }
        }
        return true;
    }

    // ADR-038 — the ordered library search path. Directories come from (in this
    // precedence) the file_search_path(library, Dir) / library_directory(Dir)
    // dynamic facts, the AddLibraryDirectory API, the SHUMWAY_LIBRARY_PATH env
    // var, and (added by the REPL/CLI) the shipped lib/ directory. Lazily built
    // so the env read happens once, on first library resolution.
    /// <summary>ADR-076: what a rebuild of the bundle at <paramref name="full"/>
    /// looks things up in: the files beside it, then the library search path.</summary>
    private BundleRebuild.Context RebuildBeside(string full)
    {
        string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(full)) ?? ".";
        var dirs = new List<string> { dir };
        if (_libraryDirs is not null) dirs.AddRange(_libraryDirs);
        return new BundleRebuild.Context
        {
            BaseDirectory = dir,
            FindFile = file =>
            {
                foreach (string d in dirs)
                {
                    string candidate = System.IO.Path.Combine(d, file);
                    if (ProgramFileExists(candidate)) return candidate;
                }
                return null;
            },
            LibraryDirs = dirs,
            Warn = message => Warn("warning: " + message),
        };
    }

    private List<string>? _libraryDirs;

    private void EnsureLibraryDirs()
    {
        if (_libraryDirs is not null) return;
        _libraryDirs = new List<string>();
        string? env = Environment.GetEnvironmentVariable("SHUMWAY_LIBRARY_PATH");
        if (!string.IsNullOrEmpty(env))
            // Trim() by hand rather than StringSplitOptions.TrimEntries, which
            // is a .NET 5+ enum value an #if cannot paper over.
            foreach (string entry in env.Split(System.IO.Path.PathSeparator,
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string d = entry.Trim();
                if (d.Length == 0) continue;
                // Each entry may carry a :dialect tag (ADR-040 D5.2).
                AddLibraryDirectorySpec(d);
            }
    }

    private void AddLibraryDirNormalized(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string full;
        try { full = _directory.FullPath(path); } catch { full = path; }
        if (_libraryDirs!.Contains(full, StringComparer.OrdinalIgnoreCase)) return;
        _libraryDirs!.Add(full);
        try { _directory.AddHostLibrary(full); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.IOException) { }
    }

    /// <summary>Asked when <c>use_module(library(Name))</c> resolves to a
    /// source file (ADR-038): the host may return another file to load in its
    /// place, typically a bundle it compiles from that source the first time
    /// it is needed, or null to load the source. Called with the library's
    /// name and the source's full path, on the thread doing the load; a
    /// library the engine replaces with its own (a native override) never
    /// reaches it.</summary>
    public Func<string, string, string?>? LibrarySourceResolver { get; set; }

    /// <summary>Asked when <c>use_module(library(Name))</c> resolves to a
    /// bundle (ADR-038), with the bundle as the load has read it. False, and
    /// the library loads as one that has no bundle: from its source, through
    /// <see cref="LibrarySourceResolver"/>. A host that keeps the bundles it
    /// compiles refuses one it can no longer use and compiles the library
    /// again. Called with the library's name, the bundle's full path and the
    /// bundle, on the thread doing the load; not for the bundle the resolver
    /// answers with after a refusal.</summary>
    public Func<string, string, Bundle, bool>? LibraryBundleFilter { get; set; }

    /// <summary>Adds <paramref name="path"/> to this engine's library search
    /// path (ADR-038), so a later <c>use_module(library(X))</c> can resolve
    /// <c>X.pl</c> / <c>X.shum</c> under it. Idempotent; the directory need not
    /// exist yet.</summary>
    public void AddLibraryDirectory(string path)
    {
        EnsureLibraryDirs();
        AddLibraryDirNormalized(path);
    }

    /// <summary>Adds a library directory from a CLI/env spec that may carry a
    /// dialect tag as a leading <c>dialect:</c> prefix (ADR-040 D5.2) — e.g.
    /// <c>scryer:C:/Scryer/lib</c> or <c>swi:/opt/swipl/library</c>. Leading is
    /// drive-letter-safe by construction: the prefix (before the first colon) is
    /// a dialect only when it is a known one, and a Windows drive letter
    /// (<c>C</c>, <c>D</c>) never is — so a plain path (<c>C:/foo</c>) or an
    /// untagged dir is unaffected. Accepted in <c>SHUMWAY_LIBRARY_PATH</c> entries
    /// and the REPL/CLI <c>-L</c> flag alike.</summary>
    public void AddLibraryDirectorySpec(string spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return;
        int colon = spec.IndexOf(':');
        if (colon > 0)
        {
            string prefix = spec[..colon];
            if (DialectRegistry.IsKnownDialect(prefix))
            {
                AddLibraryDirectory(spec[(colon + 1)..], prefix);
                return;
            }
        }
        AddLibraryDirectory(spec);
    }

    /// <summary>Adds Shumway's shipped default library directories to the search
    /// path (ADR-038): a <c>lib/</c> folder beside the running executable (where
    /// the REPL/CLI's copy of the repo <c>lib/</c> lands, and where <c>--exe</c>
    /// deploys it) and, if different, a <c>lib/</c> under the current directory.
    /// The REPL/CLIs call this at startup so <c>use_module(library(X))</c> finds
    /// the bundled libraries with no configuration.</summary>
    public void AddDefaultLibraryDirectories()
    {
        AddLibraryDirIfExists(System.IO.Path.Combine(AppContext.BaseDirectory, "lib"));
        AddLibraryDirIfExists(System.IO.Path.Combine(
            System.IO.Directory.GetCurrentDirectory(), "lib"));
    }

    private void AddLibraryDirIfExists(string path)
    {
        try
        {
            if (System.IO.Directory.Exists(path)) AddLibraryDirectory(path);
        }
        catch { /* an inaccessible probe path is simply skipped */ }
    }

    // The library directories in resolution order: dynamic facts first (so a
    // program's own :- file_search_path / library_directory wins), then the
    // API/env/shipped dirs.
    internal IEnumerable<string> EnumerateLibraryDirs()
    {
        int fsp = FunctorTable.Intern(AtomTable.Intern("file_search_path", permanent: true).Id, 2);
        if (_dynStore.TryGetClauses(fsp, out var fspClauses))
            foreach (Clause cl in fspClauses)
                if (cl.Term is CompoundTerm { Functor: "file_search_path",
                        Args: [AtomTerm { Name: "library" }, var d] }
                    && TryDirText(d, out string dir))
                    yield return dir;

        int ld = FunctorTable.Intern(AtomTable.Intern("library_directory", permanent: true).Id, 1);
        if (_dynStore.TryGetClauses(ld, out var ldClauses))
            foreach (Clause cl in ldClauses)
                if (cl.Term is CompoundTerm { Functor: "library_directory", Args: [var d] }
                    && TryDirText(d, out string dir))
                    yield return dir;

        EnsureLibraryDirs();
        foreach (string d in _libraryDirs!) yield return d;
    }

    private static bool TryDirText(Term t, out string dir)
    {
        switch (t)
        {
            case AtomTerm a: dir = a.Name; return true;
            case StringTerm s: dir = s.Content; return true;
            default: dir = ""; return false;
        }
    }

    /// <summary>Reads a <c>library(...)</c> argument as a relative library name:
    /// a plain atom (<c>lists</c>), or a <c>/</c>-path of atoms for a
    /// subdirectory library (SWI's <c>library(dcg/basics)</c> →
    /// <c>"dcg/basics"</c>, resolved against each search dir).</summary>
    private static bool TryLibraryRelName(Term t, out string rel)
    {
        switch (t)
        {
            case AtomTerm a: rel = a.Name; return true;
            case CompoundTerm { Functor: "/", Args: [var l, var r] }
                when TryLibraryRelName(l, out string ls) && TryLibraryRelName(r, out string rs):
                rel = ls + "/" + rs;
                return true;
            default: rel = ""; return false;
        }
    }

    /// <summary>Resolves <c>library(<paramref name="name"/>)</c> to a file on the
    /// library search path (ADR-038): in search-path order, the first directory
    /// with <c>name.pl</c> or <c>name.shum</c>. With both, the bundle when it is
    /// not older than its source, else the source. A bundle of another format
    /// is still the library: its load rebuilds it, or refuses it with the
    /// reason (ADR-076). Returns the full path in <paramref name="path"/>, or
    /// <c>false</c> if none is found.</summary>
    internal bool TryResolveLibrary(string name, out string path)
    {
        foreach (string dir in EnumerateLibraryDirs())
        {
            string? source = Existing(System.IO.Path.Combine(dir, name + ".pl"));
            string? bundle = Existing(System.IO.Path.Combine(dir, name + ".shum"));
            string? chosen = source is null ? bundle
                : bundle is null ? source
                : BundleIsTheLibrary(source, bundle) ? bundle : source;
            if (chosen is null) continue;
            path = System.IO.Path.GetFullPath(chosen);
            return true;
        }
        path = "";
        return false;

        string? Existing(string candidate)
        {
            try { return ProgramFileExists(candidate) ? candidate : null; }
            catch { return null; }   // an invalid path component
        }

        static bool BundleIsTheLibrary(string source, string bundle)
        {
            try
            {
                if (System.IO.File.GetLastWriteTimeUtc(bundle) < System.IO.File.GetLastWriteTimeUtc(source))
                    return false;
                using var file = System.IO.File.OpenRead(bundle);
                var magic = new byte[4];
                return file.Read(magic, 0, 4) == 4 && BundleReader.IsBundle(magic);
            }
            catch { return false; }
        }
    }

    // ADR-038 — the module name the most recent consult defined, set at
    // manifest creation (ConsultPipeline). A nested library consult sets it, so
    // ExecuteUseModuleDirective reads it right after ConsultFile returns to learn
    // which module a use_module(library(X)) actually loaded (X.pl may declare a
    // module named other than X).
    internal string? _lastConsultedModuleName;

    // ADR-038 — resolved library path → the module its file defined, so a second
    // import of the same library (idempotent, not re-consulted) still yields the
    // module name for the importer's import table.
    private readonly Dictionary<string, string> _libraryModuleByPath =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Executes a <c>use_module/1</c> directive body.
    /// <c>library(Name)</c> loads a constraint/compatibility library or resolves
    /// a <c>.pl</c>/<c>.shum</c> on the search path; a plain atom names a file to
    /// consult. Returns the name of the loaded <em>export-qualified</em> module
    /// (ADR-038 — the importer builds its import table from this module's
    /// exports), or <c>null</c> for a legacy bare-global module, a baked library,
    /// or an unresolved/failed import. <paramref name="throwOnUnresolved"/>
    /// selects behaviour for an unknown library / missing file: the consult-time
    /// directive path warns and continues (<c>false</c>); the goal-form
    /// <c>use_module/1</c> builtin raises an ISO error (<c>true</c>).</summary>
    // Depth of use_module-driven loads in progress. A module file consulted
    // directly (depth 0 — REPL command line, consult/1, embedding
    // ConsultFile/ConsultString) auto-imports its exports into `user`
    // (SWI behaviour); a dependency loaded via use_module only feeds the
    // IMPORTER's table.
    internal int _useModuleLoadDepth;

    internal string? ExecuteUseModuleDirective(Term spec, bool throwOnUnresolved = false)
    {
        _useModuleLoadDepth++;
        try { return ExecuteUseModuleDirectiveCore(spec, throwOnUnresolved); }
        finally { _useModuleLoadDepth--; }
    }

    private string? ExecuteUseModuleDirectiveCore(Term spec, bool throwOnUnresolved)
    {
        if (spec is CompoundTerm { Functor: "library", Args: [var libArg] }
            && TryLibraryRelName(libArg, out string libName))
        {
            // (1) the engine's own libraries take precedence. An
            // export-qualified one hands its name back so the caller imports
            // it where the directive stands (the module, or user for the goal
            // form); a legacy one stays bare-global, with nothing to import.
            if (LibraryBundles.IsEngineLibrary(libName))
            {
                UseLibrary(libName);
                return _modules.TryGetValue(libName, out var libManifest)
                       && libManifest.IsExportQualified ? libName : null;
            }
            if (CompatLibraries.IsNative(libName) && UseCompatLibrary(libName)) return libName;
            switch (libName)
            {
                default:
                    // (1.5) the module is already loaded (typically from a
                    // bundle whose manifests LoadBundle reconstructed):
                    // import straight from the live manifest — predicates
                    // and exported operators — with no file involved.
                    // SWI semantics: use_module of a loaded module imports.
                    // Unless a file of another name declared it and the library
                    // has a file of its own.
                    bool resolved = TryResolveLibrary(libName, out string libPath);
                    if (_modules.TryGetValue(libName, out var loadedManifest)
                        && loadedManifest.IsExportQualified
                        && !(resolved && !_modulesFromBundles.Contains(libName)
                            && _moduleSourceFile.TryGetValue(libName, out string? declaredIn) && declaredIn is not null
                            && !string.Equals(System.IO.Path.GetFileNameWithoutExtension(declaredIn), libName,
                                StringComparison.OrdinalIgnoreCase)))
                        return libName;
                    // (2) ADR-038 — a .pl/.shum on the library search path.
                    if (resolved)
                    {
                        // ADR-040 — the SWI-shipped version of a native-override
                        // candidate (detected by its marker in the file) can't run
                        // here; discard the load and use Shumway's native equivalent
                        // (use_module becomes a no-op). A non-candidate, or a
                        // same-named file without the marker, loads normally.
                        // ADR-040 D5.2 — a dir tagged with a dialect loads its
                        // libraries in that dialect (name resolution +
                        // double_quotes) for the whole subtree. Computed before
                        // the override check: a native override can be
                        // dialect-sensitive (trealla's freeze wrapper), so it
                        // must run inside the same dialect scope the file
                        // itself would have loaded under.
                        string? dirDialect = DialectForResolvedPath(libPath);
                        if (ShouldUseNativeOverride(libName, libPath))
                        {
                            string? overrideModule = dirDialect is not null
                                ? WithDialect(dirDialect, () => LoadNativeOverride(libName))
                                : LoadNativeOverride(libName);
                            return libName == "atts" ? "atts" : overrideModule;
                        }
                        if (LibrarySourceResolver is { } resolve
                            && libPath.EndsWith(".pl", StringComparison.OrdinalIgnoreCase)
                            && resolve(libName, libPath) is { } replaced)
                        {
                            libPath = replaced;
                            dirDialect = DialectForResolvedPath(libPath);
                        }
                        return dirDialect is not null
                            ? WithDialect(dirDialect, () => LoadResolvedLibrary(libName, libPath, raise: throwOnUnresolved))
                            : LoadResolvedLibrary(libName, libPath, raise: throwOnUnresolved);
                    }
                    // (3) built-in Scryer/Trealla compatibility table. Most
                    // entries are bare-global (nothing to import); the ones
                    // that are real export-qualified modules (atts — the
                    // hProlog-compat wrappers shadow the raw builtins for
                    // importers only — and quads) flow their name back so
                    // RecordImports activates their exports and operators.
                    if (UseCompatLibrary(libName))
                        return _modules.TryGetValue(libName, out var compatM)
                               && compatM.IsExportQualified
                            ? libName : null;
                    // (4) genuinely unknown.
                    if (throwOnUnresolved)
                        throw new Shumway.Core.PrologRuntimeException(
                            "existence_error", "library",
                            (object)new Shumway.Compiler.Ast.AtomTerm(libName));
                    // Name where it looked. "Unknown library" alone leaves the
                    // reader guessing between a misspelling, a search path that
                    // was never added, and a file that is not where it is
                    // expected — three different fixes.
                    // Recorded as well as warned: the warning goes to a text
                    // sink, and a caller that only sees "did anything throw"
                    // cannot tell this apart from a successful load.
                    NoteUnresolvedImport(libName);
                    string searched = string.Join(", ", EnumerateLibraryDirs());
                    Warn($"warning: unknown library '{libName}' in use_module/1 — ignored"
                       + (searched.Length == 0
                            ? " (the library search path is empty)"
                            : $" (searched: {searched})"));
                    return null;
            }
        }
        if (spec is AtomTerm fileAtom)
        {
            string path = fileAtom.Name;
            CheckFileName(fileAtom);
            if (_consultBaseDir is not null && !PrologPath.IsRooted(path))
                path = System.IO.Path.Combine(_consultBaseDir, path);
            path = _directory.Resolve(path);
            if (!System.IO.Path.HasExtension(path) && SourceFileExists(path + ".pl"))
                path += ".pl";
            bool refused = !_directory.MayRead(path);
            bool exists = !refused && SourceFileExists(path);
            // A module that is loaded and is what the name means: importing it
            // again loads nothing.
            if (_modules.ContainsKey(fileAtom.Name) && IsLoadedModuleOf(fileAtom.Name, exists ? path : null))
                return ExportQualifiedNameOrNull(fileAtom.Name);
            if (!exists)
            {
                if (throwOnUnresolved)
                    throw new Shumway.Core.PrologRuntimeException(
                        refused ? "permission_error" : "existence_error",
                        refused ? "open,source_sink" : "source_sink",
                        (object)new Shumway.Compiler.Ast.AtomTerm(fileAtom.Name));
                if (refused)
                {
                    Warn($"warning: use_module({fileAtom.Name}): this engine's programs may not read that file; "
                       + "it is not loaded");
                    return null;
                }
                Warn(
                    $"warning: use_module/1 target '{fileAtom.Name}' not found — ignored");
                return null;
            }
            return LoadResolvedLibrary(fileAtom.Name, path, raise: throwOnUnresolved);
        }
        return null;
    }

    // Whether `use_module(name)` means the module of that name that is loaded,
    // and not a file to load: `path` is the file the name resolves to, null
    // when there is none. One that came in a bundle or from a text without a
    // file is what the name means; one that exists only because something
    // named it never is, and neither is one another file declared under a name
    // that is not its own.
    private bool IsLoadedModuleOf(string name, string? path)
    {
        if (_modules[name].NamedOnly) return false;
        if (path is null || _modulesFromBundles.Contains(name)
            || !_moduleSourceFile.TryGetValue(name, out string? file) || file is null)
            return true;
        string full;
        try { full = _directory.FullPath(path); }
        catch { return true; }
        if (string.Equals(full, file, StringComparison.OrdinalIgnoreCase)) return false;   // by its path
        if (!string.Equals(System.IO.Path.GetFileName(full), System.IO.Path.GetFileName(file),
                StringComparison.OrdinalIgnoreCase))
            return false;
        Warn($"warning: use_module({name}): module {name} is loaded from {file}; {full} is not loaded");
        return true;
    }

    // Consults a library resolved off the search path, idempotently, and returns
    // the loaded module's name when it is export-qualified (ADR-038), else null.
    // ConsultFile is extension-routed (.shum → LoadBundle, else source). A failed
    // import warns and continues — a predicate genuinely needed surfaces a clearer
    // existence_error at its call site — rather than aborting the importing consult.
    private string? LoadResolvedLibrary(string name, string path, bool refusedBefore = false, bool raise = false)
    {
        string full;
        try { full = _directory.FullPath(path); }
        catch { full = path; }

        // This load began in that file: it imports what the file declares.
        for (int i = _loadingFiles.Count - 1; i >= 0; i--)
            if (_loadingFiles[i] is { Settled: false } loading
                && string.Equals(loading.Path, full, StringComparison.OrdinalIgnoreCase))
                return loading.Exports is null ? null : loading.Module;

        // Already loaded, and still what was loaded: importing it again is the
        // no-op it should be. Changed on disk is the other case — someone is
        // editing it — and then reloading the importer has to bring the change
        // in, or the program runs against a version that no longer exists.
        bool changed = FileDiffersFromLoad(full);
        if (!changed)
        {
            if (_libraryModuleByPath.TryGetValue(full, out string? known))
                return ExportQualifiedNameOrNull(known);
            if (_consultedPaths.Contains(full))
            {
                // Loaded by another route: consulted, or named on the command line.
                foreach (var (module, file) in _moduleSourceFile)
                    if (string.Equals(file, full, StringComparison.OrdinalIgnoreCase))
                        return ExportQualifiedNameOrNull(module);
                return null;
            }
        }
        try
        {
            // "The module this consult declared" is a source-file notion: a
            // .shum holds many modules and brings them all in at once, so it
            // sets nothing. Cleared first either way, so a stale name from an
            // earlier load cannot be mistaken for this one's.
            bool isBundle = path.EndsWith(".shum", System.StringComparison.OrdinalIgnoreCase);
            _lastConsultedModuleName = null;

            // Reloading replaces what the file defines rather than adding to it;
            // a first load has nothing to replace, so the two are the same call.
            if (isBundle) _libraryBundleLoadDepth++;
            try
            {
                if (_consultedPaths.Contains(full)) ReconsultFile(path);
                else if (isBundle && !refusedBefore && !BundleReader.IsCurrentFile(full))
                {
                    // Written with another format (BundleFormat.Stamp): built
                    // again from its recipe, in memory (ADR-076), or refused
                    // with the reason. A library a page compiled from its
                    // source is compiled from it again, as the page does.
                    byte[] stale = System.IO.File.ReadAllBytes(full);
                    if (BundleFormat.HeaderRecipe(stale)?.Recipe is { Tool: "page" }
                        && TryResolveLibrarySource(name, out _))
                    {
                        Warn($"warning: library({name}): its bundle was written with another format "
                           + "and is not loaded; its source is");
                        return LoadLibraryWithNoBundle(name);
                    }
                    Bundle rebuilt;
                    try
                    {
                        rebuilt = BundleReader.FromBytes(BundleRebuild.Rebuild(
                            stale, System.IO.Path.GetFileName(full), RebuildBeside(full)));
                    }
                    catch (RebuildRefusedException ex)
                    {
                        throw new System.IO.InvalidDataException($"library({name}): {ex.Message}");
                    }
                    Warn($"warning: library({name}): its bundle was written with another format of "
                       + "compiled code; it was rebuilt from what it says it was built from");
                    LoadBundleLinkingLive(() => LoadBundleCore(
                        rebuilt, System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(full))));
                    ImportLoadedBundleIntoUser();
                }
                else if (isBundle && !refusedBefore && LibraryBundleFilter is { } accepts)
                {
                    // Read here, once: the host is asked about the bundle the
                    // load is about to take.
                    var bundle = BundleReader.ReadFromFile(full);
                    if (!accepts(name, full, bundle)) return LoadLibraryWithNoBundle(name);
                    LoadBundleLinkingLive(() => LoadBundleCore(
                        bundle, System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(full))));
                    ImportLoadedBundleIntoUser();
                }
                else ConsultFile(path);
            }
            finally
            {
                if (isBundle) _libraryBundleLoadDepth--;
            }

            // ADR-035: a library bundle is code the user did not write, as
            // clpfd is. Release-compiled is not enough: the interpreter raises
            // a port at every call, and unmarked, a step stops in it.
            if (isBundle)
                foreach (string module in Bundles.LastLoadedModules)
                    if (module != DefaultModuleName) MarkModuleNonDebuggable(module);

            // From a bundle, the module being imported is the one named like the
            // library — which is what `library(clpz)` asked for. Without this an
            // export-qualified module loaded from a bundle fed no import table,
            // so its predicates were invisible to the importer (the operators
            // arrived, the predicates did not).
            string? loaded = isBundle
                ? (_modules.ContainsKey(name) ? name : null)
                : _lastConsultedModuleName;
            if (loaded is not null) _libraryModuleByPath[full] = loaded;
            return ExportQualifiedNameOrNull(loaded);
        }
        // A goal that halts, aborts or is cancelled inside the load does so.
        catch (System.Exception ex) when (ex is not IRunExit and not OperationCanceledException)
        {
            // The goal use_module/1,2 raises what the load raised. The
            // directive warns and the file that imports goes on.
            if (raise) throw;
            Warn($"warning: {name} was not loaded: {ex.Message}");
            return null;
        }
    }

    // The library's bundle is not one to load (another format, or the host
    // refused it through LibraryBundleFilter): its source, and what the
    // host's resolver gives for it, which may be the bundle it has just
    // compiled where the other was.
    private string? LoadLibraryWithNoBundle(string name)
    {
        if (!TryResolveLibrarySource(name, out string source))
        {
            Warn($"warning: use_module(library({name})): its bundle was refused and it has no source");
            return null;
        }
        string load = LibrarySourceResolver?.Invoke(name, source) ?? source;
        return LoadResolvedLibrary(name, load, refusedBefore: true);
    }

    private bool TryResolveLibrarySource(string name, out string source)
    {
        foreach (string dir in EnumerateLibraryDirs())
        {
            string candidate = System.IO.Path.Combine(dir, name + ".pl");
            if (!ProgramFileExists(candidate)) continue;
            source = System.IO.Path.GetFullPath(candidate);
            return true;
        }
        source = "";
        return false;
    }

    /// <summary>One bare module aliased into <c>user</c> (or, for a collision
    /// skip, the indicators that collided).</summary>
    internal readonly record struct BareModulePromotion(
        string Module, List<(string Name, int Arity)> Predicates);

    /// <summary>The outcome of <see cref="PromoteBareBundleModulesToUser"/>:
    /// modules whose locals were aliased into <c>user</c>, and modules skipped
    /// wholesale because a predicate name collided, each the first time it is.</summary>
    internal readonly record struct BundlePromotionResult(
        List<BareModulePromotion> Promoted,
        List<BareModulePromotion> SkippedForCollision);

    private readonly HashSet<string> _bareModulesReportedSkipped = new(StringComparer.Ordinal);

    // Keyed by what it is computed from: the libraries and their locals, which
    // change only with a load. With it, the module each name is from (its
    // index in _bareLibraryModules) and the locals of each module it holds.
    private Dictionary<int, int>? _bareLibraryAliases;
    private Dictionary<int, int>? _bareLibraryAliasOwners;
    private int[] _bareLibraryAliased = Array.Empty<int>();
    private (int Modules, int Locals) _bareLibraryAliasesKey = (-1, -1);

    /// <summary>ADR-056, amendment: the bare name of each local of a library
    /// whose predicates are user's, to its module's functor, for the links of
    /// the program, so that a call another bundle compiled finds it as it finds
    /// the source's. The library loaded first answers for a name two define.
    /// <c>null</c> when there is no such library.</summary>
    internal IReadOnlyDictionary<int, int>? BareLibraryAliases()
    {
        if (_bareLibraryModules.Count == 0) return null;
        // A module of an attached library whose code is not in has no address
        // for an alias to lead to: a call to it stays unresolved and brings it
        // in, and the adoption of its code then names the call (ADR-075).
        var counts = new int[_bareLibraryModules.Count];
        int locals = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            string module = _bareLibraryModules[i];
            counts[i] = !IsCodePending(module) && _precompiledModuleLocals.TryGetValue(module, out var set)
                ? set.Count : 0;
            locals += counts[i];
        }
        var key = (_bareLibraryModules.Count, locals);
        if (_bareLibraryAliases is not null && key == _bareLibraryAliasesKey) return _bareLibraryAliases;
        // Modules are only added and their locals only grow: the modules whose
        // locals changed are added to a copy of the map (a link may hold the
        // one it was given), and a name goes to the module that comes first,
        // as in a map built whole. Anything that shrank builds it whole.
        bool whole = _bareLibraryAliases is null || _bareLibraryAliasOwners is null
            || _bareLibraryAliased.Length > counts.Length;
        for (int i = 0; !whole && i < counts.Length && i < _bareLibraryAliased.Length; i++)
            if (counts[i] < _bareLibraryAliased[i]) whole = true;
        var map = whole ? new Dictionary<int, int>() : new Dictionary<int, int>(_bareLibraryAliases!);
        var owners = whole ? new Dictionary<int, int>() : new Dictionary<int, int>(_bareLibraryAliasOwners!);
        for (int i = 0; i < counts.Length; i++)
        {
            int had = whole || i >= _bareLibraryAliased.Length ? 0 : _bareLibraryAliased[i];
            if (counts[i] == had) continue;
            string module = _bareLibraryModules[i];
            foreach (int fid in _precompiledModuleLocals[module])
            {
                if (IsMetaHelperFunctorName(fid)) continue;
                if (owners.TryGetValue(fid, out int from) && from <= i) continue;
                map[fid] = MangleFunctor(module, fid);
                owners[fid] = i;
            }
        }
        _bareLibraryAliases = map;
        _bareLibraryAliasOwners = owners;
        _bareLibraryAliased = counts;
        _bareLibraryAliasesKey = key;
        return map;
    }

    /// <summary>REPL usability (ADR-038): a bundle loaded interactively leaves
    /// the top level standing in <c>user</c>, so the bundle's module-local
    /// predicates are invisible — unlike consulting the equivalent source,
    /// where you stand in the file's module and can call its predicates. Alias
    /// each "bare" (non-export-qualified) module's local predicates into
    /// <c>user</c>'s import table (<c>name → module</c>, resolving to
    /// <c>module$name</c>) so the top level can call them. Libraries
    /// (<c>:- module(Name, [Exports])</c>) are never touched — their names are
    /// deliberately namespaced.
    ///
    /// <para>Full fidelity to "standing in the module": <c>user</c> also
    /// inherits each promoted module's import table, so a raw goal using a name
    /// the module imported from a library (e.g. <c>X in 1..3</c> when it did
    /// <c>use_module(library(clpz))</c>) resolves the same way the module's own
    /// clauses do.</para>
    ///
    /// <para>Collisions are handled all-or-nothing per module: if any name a
    /// module would contribute to <c>user</c> (a local alias or an inherited
    /// import) would land under two different targets — another bare module's,
    /// or one already claimed in <c>user</c> — that whole module is skipped, so
    /// <c>user</c> never sees a module half-promoted. The decision is computed
    /// over all candidates at once, so a name shared by two modules skips both.
    /// Public/dynamic predicates are already bare-global and need no alias.</para>
    ///
    /// <para>The compiler's control helpers (<c>$shum_disj_N</c> and the rest) are
    /// never aliased: only their own module's clauses call them, and two bundles
    /// linked apart mint the same names. A module an earlier call promoted is no
    /// longer a candidate; its aliases are part of what <c>user</c> resolves.</para></summary>
    internal BundlePromotionResult PromoteBareBundleModulesToUser()
    {
        var promoted = new List<BareModulePromotion>();
        var skipped = new List<BareModulePromotion>();
        if (!_modules.TryGetValue(DefaultModuleName, out ModuleManifest? userManifest))
            return new BundlePromotionResult(promoted, skipped);

        // Bare candidates: non-library modules with a local that user does not
        // resolve to them yet.
        var candidates = new List<string>();
        foreach (var (name, m) in _modules)
        {
            if (name == DefaultModuleName || name == PreludeModuleName) continue;
            if (m.IsExportQualified) continue;   // library — never promote
            if (_bareLibraryModules.Contains(name)) continue;   // user's already
            if (!_precompiledModuleLocals.TryGetValue(name, out var locals)) continue;
            foreach (int fid in locals)
                if (!IsMetaHelperFunctorName(fid)
                    && !(userManifest.Imports.TryGetValue(fid, out string? to) && to == name))
                {
                    candidates.Add(name);
                    break;
                }
        }
        if (candidates.Count == 0)
            return new BundlePromotionResult(promoted, skipped);

        // Each candidate contributes name→target entries: a local fid targets
        // its own module (module$name); an imported fid targets its source.
        List<(int Fid, string Target)> Contributions(string mod)
        {
            var list = new List<(int, string)>();
            foreach (int fid in _precompiledModuleLocals[mod])
                if (!IsMetaHelperFunctorName(fid)) list.Add((fid, mod));
            foreach (var (fid, src) in _modules[mod].Imports) list.Add((fid, src));
            return list;
        }

        // Global fid → distinct targets, seeded with what user already resolves,
        // so >1 target on a fid means a genuine disagreement (a collision).
        var targets = new Dictionary<int, HashSet<string>>();
        foreach (var (fid, src) in userManifest.Imports)
            (targets[fid] = new HashSet<string>()).Add(src);
        foreach (string mod in candidates)
            foreach (var (fid, tgt) in Contributions(mod))
            {
                if (!targets.TryGetValue(fid, out var set))
                    targets[fid] = set = new HashSet<string>();
                set.Add(tgt);
            }

        bool changed = false;
        foreach (string mod in candidates)
        {
            var contrib = Contributions(mod);
            // Collision = any contributed fid whose global target set disagrees.
            var colliding = new List<(string Name, int Arity)>();
            foreach (var (fid, _) in contrib)
                if (targets[fid].Count > 1)
                {
                    var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
                    colliding.Add((Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "?", arity));
                }
            if (colliding.Count > 0)
            {
                // Still a candidate on later calls, so that its names keep
                // counting against a new module's; reported once.
                if (_bareModulesReportedSkipped.Add(mod))
                    skipped.Add(new BareModulePromotion(mod, colliding));
                continue;   // all-or-nothing: promote none of this module
            }
            // Clean — commit its locals (reported) and inherited imports (silent).
            var aliased = new List<(string, int)>();
            foreach (int fid in _precompiledModuleLocals[mod])
                if (!IsMetaHelperFunctorName(fid) && userManifest.Imports.TryAdd(fid, mod))
                {
                    changed = true;
                    var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
                    aliased.Add((Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "?", arity));
                }
            foreach (var (fid, src) in _modules[mod].Imports)
                if (userManifest.Imports.TryAdd(fid, src))
                    changed = true;
            promoted.Add(new BareModulePromotion(mod, aliased));
        }
        if (changed) InvalidatePersistent();
        return new BundlePromotionResult(promoted, skipped);
    }

    /// <summary>ADR-038 — resolves which module actually provides an export of
    /// <paramref name="sourceModule"/>. A module may list an export it does not
    /// define locally: a re-export of a predicate it imported (SICStus-style —
    /// chase the import chain to the defining module, so the importer binds
    /// straight to it), or a re-export of a bare-global builtin/prelude predicate
    /// (SWI's <c>library(terms)</c> lists the builtin <c>term_variables/2</c> for
    /// SICStus source compatibility — return <c>null</c>: no mapping, the call
    /// falls through to the bare-global). A dynamic-declared export is also
    /// <c>null</c>: dynamics bypass mangling, so the bare name is the store.</summary>
    internal string? ExportProvider(string sourceModule, int fid)
    {
        string cur = sourceModule;
        HashSet<string>? seen = null;
        while (true)
        {
            // Not all of its clauses are in yet: it defines what it lists,
            // until SettleAwaitedImports knows better.
            if (LoadingModule(cur) is { } loading && loading.Exports!.Contains(fid))
                return Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _) || _preludeFunctors.Contains(fid) ? null : cur;
            if (!_modules.TryGetValue(cur, out ModuleManifest? m)) return null;
            // A module that owns its dynamics provides an exported dynamic
            // itself (ADR-038, amendment: one predicate, shared with its
            // importers); a legacy module's dynamic export is the global one.
            if (m.OwnsDynamics && ModuleOwnsDynamicFunctor(cur, fid)) return cur;
            if (m.DynamicFunctors.Contains(fid)) return null;
            if (DefinedHeads(cur, m).Contains(fid)) return cur;
            if (!m.Imports.TryGetValue(fid, out string? next)) return null;
            if (!(seen ??= new HashSet<string>()).Add(cur)) return null;   // cycle
            cur = next;
        }
    }

    /// <summary>The files being loaded, the outermost first.</summary>
    internal readonly List<LoadingFile> _loadingFiles = new();

    /// <summary>The file being loaded that declares <paramref name="module"/>
    /// with <c>module/2</c> and has clauses to come, or null.</summary>
    internal LoadingFile? LoadingModule(string module)
    {
        for (int i = _loadingFiles.Count - 1; i >= 0; i--)
            if (_loadingFiles[i] is { Exports: not null, Settled: false } file && file.Module == module)
                return file;
        return null;
    }

    /// <summary>The loading file that decides what an import from
    /// <paramref name="source"/> is: its own, the one of the module that
    /// provides the predicate, or the one <paramref name="source"/> itself
    /// waits for. Null when nothing is left to decide.</summary>
    internal LoadingFile? AwaitedOf(string source, string? provider)
    {
        if (_loadingFiles.Count == 0) return null;
        if (LoadingModule(source) is { } own) return own;
        if (provider is not null && LoadingModule(provider) is { } from) return from;
        foreach (LoadingFile file in _loadingFiles)
            foreach (AwaitedImport import in file.Awaited)
                if (import.Importer == source) return file;
        return null;
    }

    /// <summary>ADR-038: the clauses of <paramref name="file"/>'s module are
    /// in, so an import another module took from its <c>module/2</c> line gets
    /// the module that provides it: this one, the one it imports it from, or
    /// none for a predicate every module sees. Returns the functors whose
    /// import changed, by importer.</summary>
    internal Dictionary<string, List<int>>? SettleAwaitedImports(LoadingFile file)
    {
        file.Settled = true;
        Dictionary<string, List<int>>? changed = null;
        foreach (AwaitedImport import in file.Awaited)
        {
            if (!_modules.TryGetValue(import.Importer, out ModuleManifest? importer)) continue;
            string? provider = ExportProvider(import.Source, import.Functor);
            if (provider == import.Importer) provider = null;   // its own, back through a re-export
            importer.Imports.TryGetValue(import.Functor, out string? given);
            // Another import of the name came first, and holds.
            if (provider == given || given != import.Given) continue;
            if (provider is null) importer.Imports.Remove(import.Functor);
            else importer.Imports[import.Functor] = provider;
            changed ??= new Dictionary<string, List<int>>(StringComparer.Ordinal);
            if (!changed.TryGetValue(import.Importer, out var fids)) changed[import.Importer] = fids = new List<int>();
            fids.Add(import.Functor);
        }
        file.Awaited.Clear();
        if (changed is not null) NoteImportsChanged();
        return changed;
    }

    // Clause-head sets per module, invalidated by clause-list identity + count
    // (a module reload replaces the manifest; a same-manifest consult appends)
    // and by the count of precompiled locals, which arrive without touching the
    // clause list at all.
    private readonly Dictionary<string,
        (object ClausesRef, int Count, int LocalCount, HashSet<int> Heads)>
        _moduleDefinedHeadsCache = new();

    private HashSet<int> DefinedHeads(string moduleName, ModuleManifest m)
    {
        _precompiledModuleLocals.TryGetValue(moduleName, out var locals);
        int localCount = locals?.Count ?? 0;
        if (_moduleDefinedHeadsCache.TryGetValue(moduleName, out var e)
            && ReferenceEquals(e.ClausesRef, m.Clauses) && e.Count == m.Clauses.Count
            && e.LocalCount == localCount)
            return e.Heads;
        var heads = new HashSet<int>();
        foreach (var c in m.Clauses)
            heads.Add(ConsultPipeline.HeadFunctorIdOf(c));
        // A module loaded from a bundle has no clauses — it has compiled code,
        // and what it defines is recorded as its precompiled locals. Without
        // them an export-qualified library loaded from a .shum exports names
        // that resolve to nothing: the importer's table stays empty, and the
        // predicates are invisible while the operators are not.
        if (locals is not null) heads.UnionWith(locals);
        _moduleDefinedHeadsCache[moduleName] = (m.Clauses, m.Clauses.Count, localCount, heads);
        return heads;
    }

    /// <summary>ADR-038 — imports the whole export surface of
    /// <paramref name="sourceModule"/> into the top-level <c>user</c> module's
    /// import table (first-import-wins), so an interactive query following a
    /// goal-form <c>use_module(library(X))</c> resolves the imported predicates.
    /// Invalidates the rewrite caches when it adds anything.</summary>
    internal List<int>? ImportAllExportsIntoUser(string sourceModule, bool relink = true)
        => ImportExportsIntoUser(sourceModule, only: null, relink);

    /// <summary>A bundle consulted directly imports into <c>user</c>, as a
    /// module file consulted directly does: the exports of each of its
    /// export-qualified modules that no other module of the bundle imports.
    /// What its modules import of each other stays theirs, as a source's
    /// use_module dependencies do. A use_module of the bundle imports what
    /// it asks for instead.</summary>
    internal void ImportLoadedBundleIntoUser()
    {
        if (_useModuleLoadDepth != 0) return;
        IReadOnlyList<string> loaded = Bundles.LastLoadedModules;
        var imported = new HashSet<string>(StringComparer.Ordinal);
        foreach (string module in loaded)
            if (_modules.TryGetValue(module, out var manifest))
                foreach (string source in manifest.Imports.Values) imported.Add(source);
        foreach (string module in loaded)
            if (module != DefaultModuleName && module != Prelude.ModuleName && !imported.Contains(module)
                && _modules.TryGetValue(module, out var manifest) && manifest.IsExportQualified)
                ImportAllExportsIntoUser(module);
    }

    /// <summary>As <see cref="ImportAllExportsIntoUser"/>, for the functors in
    /// <paramref name="only"/> (the goal-form <c>use_module/2</c>), or the whole
    /// export surface when it is null. The caller has checked that each one is
    /// exported. The module's exported operators come in either way, as in the
    /// directive.</summary>
    internal List<int>? ImportExportsIntoUser(string sourceModule, IReadOnlyCollection<int>? only,
        bool relink = true)
    {
        // ADR-046 — the module's exported operators become part of the
        // top-level syntax too (a directly-consulted module or a goal-form
        // use_module is a user-level import).
        ApplyExportedOperators(sourceModule, _operators);
        if (LoadingModule(sourceModule) is { } loading)
        {
            // Imported when its clauses are in.
            foreach (int fid in only ?? (IEnumerable<int>)loading.Exports!)
                loading.Awaited.Add(new AwaitedImport(DefaultModuleName, sourceModule, fid, Given: null));
            return null;
        }
        if (!_modules.TryGetValue(sourceModule, out ModuleManifest? srcManifest)) return null;
        if (!_modules.TryGetValue(DefaultModuleName, out ModuleManifest? userManifest)) return null;
        bool changed = false;
        List<int>? added = null;
        List<(int Fid, string Provider)>? addedFrom = null;
        Dictionary<string, List<int>>? kept = null;
        foreach (int fid in only ?? (IEnumerable<int>)srcManifest.ExportFunctors)
        {
            // Chase re-exports to the defining module; a re-exported bare-global
            // (builtin/prelude/dynamic) gets no mapping and resolves bare.
            if (ExportProvider(sourceModule, fid) is not { } provider) continue;
            if (userManifest.Imports.TryAdd(fid, provider))
            {
                changed = true;
                (added ??= new List<int>()).Add(fid);
                (addedFrom ??= new()).Add((fid, provider));
            }
            else if (userManifest.Imports[fid] is { } existing && existing != provider)
            {
                kept ??= new Dictionary<string, List<int>>();
                if (!kept.TryGetValue(existing, out var list))
                    kept[existing] = list = new List<int>();
                list.Add(fid);
            }
        }
        if (kept is not null)
            foreach (var (winner, fids) in kept)
                Warn(
                    $"warning: {IndicatorList(fids)} already imported from "
                    + $"'{winner}' — keeping '{winner}', ignoring '{sourceModule}'.");
        if (added is not null) WarnImportsShadowGlobals(added, sourceModule);
        if (addedFrom is not null)
            foreach (var (fid, provider) in addedFrom) NoteImportSet(userManifest, fid, provider);
        // A load that defers its marks links the import in the goal's buffer,
        // which the next setup adopts.
        if (changed && !DefersLoad(_consultDepth)) InvalidatePersistent();
        // Imported by a running goal: its code calls the bare names now.
        if (_liveConsultEngine is { } live && addedFrom is not null)
            LinkImportsLive(live, addedFrom);
        // The code that named an imported name calls the import now. A
        // consult that imports does this with its own callers.
        if (relink && added is not null) Consults.RelinkImportsIntoUser(added);
        return added;
    }

    // The prelude is exempt from shadow warnings — importing a name it also
    // defines is the libc analogy, routine and intentional.
    private const string PreludeModuleName = "$prelude";

    /// <summary>Top-level imports win over bare-global publics, so loading two
    /// libraries with overlapping surfaces (the clpfd + clpz coexistence
    /// surprise) silently reroutes bare calls. Warn, aggregated per shadowed
    /// module, when freshly added `user` imports hide an already-loaded
    /// module's public predicates.</summary>
    private void WarnImportsShadowGlobals(List<int> addedFids, string sourceModule)
    {
        Dictionary<string, List<int>>? shadowed = null;
        foreach (int fid in addedFids)
        {
            foreach (var (modName, m) in _modules)
            {
                if (modName == DefaultModuleName || modName == PreludeModuleName
                    || modName == sourceModule) continue;
                if (!m.PublicFunctors.Contains(fid)) continue;
                shadowed ??= new Dictionary<string, List<int>>();
                if (!shadowed.TryGetValue(modName, out var list))
                    shadowed[modName] = list = new List<int>();
                list.Add(fid);
                break;
            }
        }
        if (shadowed is null) return;
        foreach (var (owner, fids) in shadowed)
            Warn(
                $"warning: importing {IndicatorList(fids)} from '{sourceModule}' "
                + $"shadows the global definition(s) from '{owner}' at the top level.");
    }

    /// <summary>The reverse load order: a module's bare-global publics landing
    /// while `user` already imports those names — the imports keep winning, so
    /// the newly loaded module's definitions are unreachable bare. Aggregated
    /// per import source.</summary>
    internal void WarnPublicShadowedByUserImports(string moduleName, ModuleManifest manifest)
    {
        if (moduleName == DefaultModuleName || moduleName == PreludeModuleName) return;
        if (!_modules.TryGetValue(DefaultModuleName, out ModuleManifest? user)) return;
        if (user.Imports.Count == 0) return;
        Dictionary<string, List<int>>? bySource = null;
        foreach (int fid in manifest.PublicFunctors)
        {
            if (!user.Imports.TryGetValue(fid, out var src) || src == moduleName) continue;
            bySource ??= new Dictionary<string, List<int>>();
            if (!bySource.TryGetValue(src, out var list))
                bySource[src] = list = new List<int>();
            list.Add(fid);
        }
        if (bySource is null) return;
        foreach (var (src, fids) in bySource)
            Warn(
                $"warning: the global {IndicatorList(fids)} from '{moduleName}' "
                + $"is shadowed at the top level by the existing import(s) from '{src}'.");
    }

    /// <summary>Consult-path recording of `user`-level imports (a
    /// <c>:- use_module</c> in a plain non-module file). Directive semantics
    /// keep the last import on a collision (unchanged); emits the same
    /// user-level shadow warnings as the goal-form import.</summary>
    internal void RecordUserImports(
        ModuleManifest userManifest, IEnumerable<KeyValuePair<int, string>> imports)
    {
        Dictionary<string, List<int>>? addedBySource = null;
        foreach (var (fid, src) in imports)
        {
            if (userManifest.Imports.TryGetValue(fid, out var existing))
            {
                if (existing != src)
                {
                    Warn(
                        $"warning: {IndicatorList(new List<int> { fid })} import from "
                        + $"'{src}' replaces the earlier import from '{existing}'.");
                    userManifest.Imports[fid] = src;
                    NoteImportSet(userManifest, fid, src);
                }
                continue;
            }
            userManifest.Imports[fid] = src;
            NoteImportSet(userManifest, fid, src);
            addedBySource ??= new Dictionary<string, List<int>>();
            if (!addedBySource.TryGetValue(src, out var list))
                addedBySource[src] = list = new List<int>();
            list.Add(fid);
        }
        if (addedBySource is not null)
        {
            foreach (var (src, fids) in addedBySource)
                WarnImportsShadowGlobals(fids, src);
        }
    }

    private readonly Dictionary<string,
        (object ClausesRef, int ClauseCount, int PublicCount, int ExportCount,
         HashSet<int> Mangled)> _moduleMangledCache = new();

    /// <summary>The (module, functor) pairs behind the qualified
    /// <c>current_predicate(M:PI)</c>: what each module defines — clause
    /// heads, its <c>:- dynamic</c> declarations, a precompiled bundle's
    /// recorded locals and publics. Imports and re-exports are not
    /// definitions and are absent. Names are the user-facing bare spelling
    /// (manifests hold pre-rewrite clauses); <c>$</c>-names never surface.
    /// Modules sorted, fids first-seen order — a stable enumeration.</summary>
    internal IEnumerable<(string Module, int Fid)> DefinedModulePredicates(string? onlyModule)
    {
        foreach (string mod in VisibleModuleNames())
        {
            if (onlyModule is not null && mod != onlyModule) continue;
            ModuleManifest manifest = _modules[mod];
            var seen = new HashSet<int>();
            bool Fresh(int fid)
            {
                if (!seen.Add(fid)) return false;
                var (atomId, _) = Shumway.Core.FunctorTable.Lookup(fid);
                string? name = Shumway.Core.AtomTable.GetById(atomId)?.Name;
                return name is { Length: > 0 } && name.IndexOf('$') < 0;
            }
            foreach (var c in manifest.Clauses)
            {
                if (c.Kind == Shumway.Compiler.Ast.ClauseKind.Directive) continue;
                int fid = ConsultPipeline.HeadFunctorIdOf(c);
                if (Fresh(fid)) yield return (mod, fid);
            }
            foreach (int fid in manifest.DynamicFunctors)
                if (Fresh(fid)) yield return (mod, fid);
            // A module that owns its dynamics defines what the store holds
            // under its name, asserted or declared (ADR-038, amendment).
            if (manifest.OwnsDynamics)
                foreach (int fid in OwnDynamicFunctorsOf(mod))
                    if (Fresh(fid)) yield return (mod, fid);
            // Legacy consult-path dynamics: the store is flat-global, but the
            // declaring module is on record (first declarer wins) — a
            // `:- dynamic` in M's source counts as M defining it.
            foreach (var (fid, declarer) in _dynamicDeclaringModule)
                if (declarer == mod && Fresh(fid)) yield return (mod, fid);
            foreach (int fid in manifest.PublicFunctors)
                if (Fresh(fid)) yield return (mod, fid);
            if (_precompiledModuleLocals.TryGetValue(mod, out var bundleLocals))
                foreach (int fid in bundleLocals)
                    if (Fresh(fid)) yield return (mod, fid);
            // user's view is the global namespace: a bare-global module's
            // publics (a bundle's program lives in a module named after its
            // file) are user's as much as a consulted clause, and user:foo(1)
            // as a goal reaches them already. The prelude's are the system's.
            if (mod == DefaultModuleName)
                foreach (int fid in GlobalStaticAndDynamicFunctors())
                    if (!IsPreludeFunctor(fid) && Fresh(fid)) yield return (mod, fid);
        }
    }

    /// <summary>What an unqualified <c>current_predicate/1</c> written in
    /// <paramref name="module"/> answers for. An export-qualified module asks
    /// about itself, as <c>current_predicate(Module:PI)</c> does (SICStus). One
    /// loaded as SWI code sees what it can call by name, as it does there: its
    /// own, its imports, the builtins and the global namespace. Any other
    /// module's predicates are global, so it sees <c>user</c>'s.</summary>
    internal IEnumerable<int> UnqualifiedPredicateView(string module)
    {
        if (!_modules.TryGetValue(module, out ModuleManifest? manifest)
            || !manifest.IsExportQualified)
        {
            foreach (var (_, fid) in DefinedModulePredicates(DefaultModuleName))
                yield return fid;
            yield break;
        }
        foreach (var (_, fid) in DefinedModulePredicates(module))
            yield return fid;
        if (manifest.Dialect != "swi") yield break;
        foreach (int fid in manifest.Imports.Keys)
            yield return fid;
        foreach (int fid in Shumway.Builtins.BuiltinsRegistry.AllRegisteredFunctorIds())
            yield return fid;
        foreach (int fid in GlobalStaticAndDynamicFunctors())
            yield return fid;
    }

    /// <summary>Whether <paramref name="module"/> exports the functor: the
    /// <c>exported</c> property of <c>predicate_property/2</c>.</summary>
    internal bool ModuleExportsFunctor(string module, int fid)
        => _modules.TryGetValue(module, out ModuleManifest? m) && m.ExportFunctors.Contains(fid);

    /// <summary>The modules a program sees, in name order: every module of
    /// the table but the engine's own (<c>$</c>-named). <c>current_module/1</c>
    /// enumerates them and <c>current_predicate(M:PI)</c> walks them.</summary>
    internal List<string> VisibleModuleNames()
    {
        var names = new List<string>();
        foreach (string mod in _modules.Keys)
            if (!mod.StartsWith('$')) names.Add(mod);
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    /// <summary>The membership form of <see cref="VisibleModuleNames"/>.</summary>
    internal bool IsVisibleModule(string module)
        => !module.StartsWith('$') && _modules.ContainsKey(module);

    /// <summary>Whether <paramref name="module"/> defines the functor — the
    /// membership form of <see cref="DefinedModulePredicates"/>, asking each
    /// of its sources instead of enumerating them: predicate_property/2 asks
    /// this for every call, and a module of thousands of clauses made each
    /// question a walk over all of them.</summary>
    internal bool ModuleDefinesFunctor(string module, int fid)
    {
        if (ModuleOwnsDynamicFunctor(module, fid)) return true;
        if (!IsVisibleModule(module)) return false;
        ModuleManifest manifest = _modules[module];
        // $-names never surface, as in the enumeration.
        var (atomId, _) = Shumway.Core.FunctorTable.Lookup(fid);
        string? name = Shumway.Core.AtomTable.GetById(atomId)?.Name;
        if (name is not { Length: > 0 } || name.IndexOf('$') >= 0) return false;
        if (ModuleClauseHeadFunctors(module, manifest).Contains(fid)) return true;
        if (manifest.DynamicFunctors.Contains(fid)) return true;
        if (_dynamicDeclaringModule.TryGetValue(fid, out string? declarer) && declarer == module)
            return true;
        if (manifest.PublicFunctors.Contains(fid)) return true;
        if (_precompiledModuleLocals.TryGetValue(module, out var bundleLocals)
            && bundleLocals.Contains(fid))
            return true;
        return module == DefaultModuleName && !IsPreludeFunctor(fid)
            && ((_dynStore.Functors.Contains(fid) && !_dynStore.IsImplicitOnly(fid))
                || GlobalStaticHeadFunctors().Contains(fid));
    }

    private readonly Dictionary<string, (object ClausesRef, int ClauseCount, HashSet<int> Heads)>
        _moduleClauseHeadsCache = new();

    /// <summary>The head functors of a module's clauses, kept until its
    /// clause list changes.</summary>
    private HashSet<int> ModuleClauseHeadFunctors(string module, ModuleManifest manifest)
    {
        if (_moduleClauseHeadsCache.TryGetValue(module, out var e)
            && ReferenceEquals(e.ClausesRef, manifest.Clauses)
            && e.ClauseCount == manifest.Clauses.Count)
            return e.Heads;
        var heads = new HashSet<int>();
        foreach (var c in manifest.Clauses)
            if (c.Kind != Shumway.Compiler.Ast.ClauseKind.Directive)
                heads.Add(ConsultPipeline.HeadFunctorIdOf(c));
        _moduleClauseHeadsCache[module] = (manifest.Clauses, manifest.Clauses.Count, heads);
        return heads;
    }

    /// <summary>The module <paramref name="module"/> imports the functor
    /// from, or null: one hop of its own import table.</summary>
    internal string? ModuleImportSource(string module, int fid)
        => _modules.TryGetValue(module, out ModuleManifest? m)
           && m.Imports.TryGetValue(fid, out string? src)
            ? src : null;

    /// <summary>Where M's viewpoint takes an import from: M's table, then,
    /// for a loaded module not declared with <c>:- module/2</c> (a
    /// <c>:- module/1</c> name, a file's name in a link), <c>user</c>'s,
    /// which its text sees when consulted (ADR-038, third amendment).</summary>
    internal string? ViewImportSource(string module, int fid)
    {
        if (ModuleImportSource(module, fid) is { } src) return src;
        return SeesUserImports(module) ? ModuleImportSource(DefaultModuleName, fid) : null;
    }

    /// <summary>ADR-038 (fifth amendment): whether <paramref name="module"/> is
    /// text without <c>:- module/2</c> given a module, which calls and asks
    /// through what <c>user</c> imports after its own imports. Not the
    /// engine's own modules (<c>$prelude</c>).</summary>
    internal bool SeesUserImports(string module)
        => module != DefaultModuleName && module.Length > 0 && module[0] != '$'
           && _modules.TryGetValue(module, out ModuleManifest? m) && !m.IsExportQualified;

    /// <summary><c>user</c>'s import table, read live.</summary>
    internal IReadOnlyDictionary<int, string> UserImportTable()
        => _modules.TryGetValue(DefaultModuleName, out ModuleManifest? user) ? user.Imports : NoImports;

    /// <summary>True when every lookup a cached transform made in <c>user</c>'s
    /// imports still finds what it found.</summary>
    internal bool UserImportLookupsStillValid(Dictionary<int, string?>? lookups)
    {
        if (lookups is null) return true;
        var imports = UserImportTable();
        foreach (var (fid, seen) in lookups)
            if ((imports.TryGetValue(fid, out string? now) ? now : null) != seen) return false;
        return true;
    }

    /// <summary>Static clauses with head functor <paramref name="fid"/> in
    /// one module — <see cref="StaticClausesFor"/> restricted to
    /// <paramref name="module"/>, for the qualified <c>clause(M:H, B)</c>.</summary>
    internal IEnumerable<Clause> StaticClausesInModule(string module, int fid)
    {
        if (!_modules.TryGetValue(module, out ModuleManifest? manifest)) yield break;
        foreach (var c in manifest.InspectableClauses)
        {
            if (c.Kind == Shumway.Compiler.Ast.ClauseKind.Directive) continue;
            if (ConsultPipeline.HeadFunctorIdOf(c) == fid) yield return c;
        }
    }

    /// <summary>True when every recorded static Module:Goal resolution of a
    /// cached transform still resolves the same today — the per-entry
    /// revalidation that lets an unrelated module load reuse the transform
    /// verbatim (a version-counter key re-transformed every qualified-goal
    /// user per consult of the clpz load chain).</summary>
    internal bool QualifiedResolutionsStillValid(
        Dictionary<(string Mod, string Name, int Arity), string?>? resolutions)
    {
        if (resolutions is null) return true;
        foreach (var (key, resolved) in resolutions)
            if (ResolveQualifiedStatic(key.Mod, key.Name, key.Arity) != resolved)
                return false;
        return true;
    }

    /// <summary>Compile-time resolution of a statically written
    /// <c>Module:Goal</c> body goal — mirrors the runtime PrepareMqualGoal
    /// chain exactly: the module's mangled definitions → its import table →
    /// the bare name (own legacy publics, globals, builtins, prelude,
    /// dynamics). Returns <c>null</c> when the module isn't loaded (keep the
    /// runtime ':'/2 dispatch; a later load makes
    /// <see cref="QualifiedResolutionsStillValid"/> re-transform the
    /// caller), except for a name no module can define (ADR-059), which is
    /// the same in a module loaded later: the compile of the goal does not
    /// depend on the load (ADR-015, the code running at the load).</summary>
    internal string? ResolveQualifiedStatic(string module, string name, int arity)
    {
        int fid = Shumway.Core.FunctorTable.Intern(
            Shumway.Core.AtomTable.Intern(name, permanent: true).Id, arity);
        if (!_modules.TryGetValue(module, out ModuleManifest? m))
            return SystemKindOf(fid) is Shumway.Builtins.PredicateKind.Iso
                or Shumway.Builtins.PredicateKind.Control ? name : null;
        if (m.OwnsDynamics)
        {
            // ADR-038 (amendment): the module's own, static or dynamic, then
            // its imports, then what it sees of the global namespace; a name
            // it cannot place is its own, resolved when it runs (point 7).
            string own = module + "$" + name;
            if (_dynStore.IsDynamic(MangleFunctor(module, fid))) return own;
            if (GetModuleMangledSet(module, m).Contains(fid)) return own;
            if (ViewImportSource(module, fid) is { } isrc)
                return ModuleOwnsDynamics(isrc) || !_dynStore.IsDynamic(fid) ? isrc + "$" + name : name;
            if (ModuleRewrite.IsMangledName(name) || IsVisibleGlobalFunctor(fid)) return name;
            return own;
        }
        // A legacy module's dynamics are global; a scan's mark is not a
        // definition and leaves the name to an import (ADR-038, sixth amendment).
        if (_dynStore.IsDynamic(fid)
            && !(_dynStore.IsImplicitOnly(fid) && ViewImportSource(module, fid) is not null))
            return name;
        if (GetModuleMangledSet(module, m).Contains(fid)) return module + "$" + name;
        if (ViewImportSource(module, fid) is { } src) return src + "$" + name;
        return name;
    }

    // The functors module `m` links under its mangled name: clause heads
    // (minus legacy publics — those stay bare) plus an export-qualified
    // module's exports, plus a precompiled bundle's locals. A dynamic fid in
    // the set is harmless: ResolveQualifiedStatic's dynamic check runs first,
    // so the fingerprint doesn't need to track dynamic promotions.
    private HashSet<int> GetModuleMangledSet(string moduleName, ModuleManifest m)
    {
        if (_moduleMangledCache.TryGetValue(moduleName, out var e)
            && ReferenceEquals(e.ClausesRef, m.Clauses)
            && e.ClauseCount == m.Clauses.Count
            && e.PublicCount == m.PublicFunctors.Count
            && e.ExportCount == m.ExportFunctors.Count)
            return e.Mangled;
        var set = new HashSet<int>();
        foreach (var c in m.Clauses)
        {
            if (c.Kind is Shumway.Compiler.Ast.ClauseKind.Directive) continue;
            set.Add(ConsultPipeline.HeadFunctorIdOf(c));
        }
        if (m.IsExportQualified) set.UnionWith(m.ExportFunctors);
        else set.ExceptWith(m.PublicFunctors);
        if (_precompiledModuleLocals.TryGetValue(moduleName, out var bundleLocals))
            set.UnionWith(bundleLocals);
        _moduleMangledCache[moduleName] =
            (m.Clauses, m.Clauses.Count, m.PublicFunctors.Count,
             m.ExportFunctors.Count, set);
        return set;
    }

    private static string IndicatorList(List<int> fids)
    {
        const int cap = 8;
        var parts = new List<string>(Math.Min(fids.Count, cap));
        for (int i = 0; i < fids.Count && i < cap; i++)
        {
            var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fids[i]);
            parts.Add($"{Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "?"}/{arity}");
        }
        string joined = string.Join(", ", parts);
        return fids.Count > cap ? $"{joined} (+{fids.Count - cap} more)" : joined;
    }

    // The module name if it names an export-qualified module (ADR-038), else null
    // — a legacy bare-global module contributes no import entries.
    private string? ExportQualifiedNameOrNull(string? moduleName) =>
        moduleName is not null
        && _modules.TryGetValue(moduleName, out ModuleManifest? m)
        && m.IsExportQualified
            ? moduleName
            : null;

    internal int _nativeBlockConsultSeq;
    // the engine's monotonic synthesized-helper sequence: every
    // consult/assert transform on this engine draws unique helper ids, so a
    // second consult's `$shum_disj_N` can never collide with the first's in the same
    // module. Per-engine (not global) so the atom space stays bounded across
    // engines/processes; the query stub uses the reserved `$q` prefix instead.
    private int _metaHelperSeq;
    internal int NextMetaHelperId() => ++_metaHelperSeq;

    /// <summary>A bundle's <see cref="Shumway.Compiler.Parsing.MetaTransform"/>
    /// helpers (<c>$shum_disj_N</c> / <c>$shum_neg_N</c> / <c>$shum_once_N</c> / …) were
    /// numbered by ShmoCompiler's per-module 0-based counter at compile time —
    /// a counter this engine's runtime <see cref="NextMetaHelperId"/> knows
    /// nothing about. But a bundled module's dynamic clauses are re-transformed
    /// at query setup with <see cref="NextMetaHelperId"/>, which also starts
    /// low, so a dynamic clause's helper can mint the same mangled functor id
    /// (e.g. <c>clpz$$shum_disj_253</c>) as a compiled static helper. The static-link
    /// partition adds the query-setup (dynamic) predicate first, so it shadows
    /// the bundled static body — a caller then reaches the wrong helper (the bug
    /// that broke clpz narrowing's bounded-domain if-then-else). Advancing the
    /// runtime counter past every bundled helper id keeps the two number ranges
    /// disjoint — the same guarantee the live/JIT path gets for free by
    /// numbering every helper (static and dynamic) from one counter.</summary>
    internal void ObserveBundleHelperId(int functorId)
    {
        var (atomId, _) = Shumway.Core.FunctorTable.Lookup(functorId);
        string name = Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "";
        // The id is the number that ends a helper's name. Of a helper only: a
        // predicate of the program may end in `_<digits>` too.
        if (Shumway.Core.GeneratedNames.HelperKind(name) is null) return;
        if (!int.TryParse(name.AsSpan(name.LastIndexOf('_') + 1), out int id)) return;
        if (id > _metaHelperSeq) _metaHelperSeq = id;
    }


    /// <summary>ADR-025 — enables the inline if-then-else lowering: an eligible
    /// plain-goal <c>(C -&gt; T ; E)</c> / <c>(A ; B)</c> compiles inside the host
    /// clause (get_level; try_me_else; cut; jump) instead of a synthesized
    /// 2-clause helper reached by a Call. Static consult paths only — the
    /// runtime assert path always uses the helper form. Default off (stage (c)
    /// of the ADR-025 rollout): a predicate with an inline ITE is not yet
    /// Tier-1-promotable (the IL compiler rejects the shape gracefully and it
    /// stays on Tier-0), so flipping this on trades Tier-1 eligibility for the
    /// Tier-0 win until the ADR's stage (b) lands. Set before consulting.</summary>
    public bool EnableInlineIte { get; set; }
}
