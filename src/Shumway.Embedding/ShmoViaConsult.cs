using Shumway.Compiler.Ast;
using Shumway.Compiler.Parsing;
using Shumway.Core;

namespace Shumway.Embedding;

/// <summary>
/// Separate compilation through the consult pipeline: an ephemeral engine
/// consults the root file(s) (resolving each <c>use_module</c> chain over the
/// given library directories), so in-file <c>term_expansion</c> /
/// <c>goal_expansion</c> hooks actually run — a library that generates
/// clauses by executing Prolog (Scryer's atts emits each module's
/// get_atts/put_atts, clpz builds its cis* arithmetic) compiles complete,
/// which the file-at-a-time <see cref="ShmoCompiler"/> cannot do.
///
/// <para>Every module the consult loaded is serialised to its own
/// <see cref="ShmoObject"/>, and each object is <b>self-contained</b>: it
/// carries its own clauses, the operators its consult defined, and the
/// dynamic seeds of the predicates it declares. So a dependency (say
/// <c>clpz</c>) compiles to the same <c>.shmo</c> regardless of which root
/// pulled it in — separate compilations and a single batch produce the same
/// object set, and any reachability-complete subset links correctly.</para>
/// </summary>
public static class ShmoViaConsult
{
    /// <summary>Consults <paramref name="rootPath"/> in a fresh engine and
    /// returns one compiled object per module the consult loaded, root first.
    /// Thin wrapper over <see cref="CompileMany"/>.</summary>
    public static List<(string ModuleName, ShmoObject Object)> Compile(
        string rootPath,
        IReadOnlyList<string> libraryDirs,
        ShmoBuildMode buildMode,
        List<ShmoCompileError> errors,
        string? dialect = null,
        System.IO.TextWriter? warnings = null)
    {
        var rich = CompileMany(
            new[] { rootPath }, libraryDirs, buildMode, errors, dialect, warnings);
        var outp = new List<(string, ShmoObject)>(rich.Count);
        foreach (var r in rich) outp.Add((r.ModuleName, r.Object));
        return outp;
    }

    /// <summary>Consults every path in <paramref name="rootPaths"/> into one
    /// ephemeral engine (so a module shared by several roots — a library, its
    /// dependencies — loads and compiles once), and returns one object per
    /// module the consult loaded. Each result carries the module's source
    /// timestamp (the <c>.pl</c> it came from, or the runtime assembly for a
    /// baked-in library) and whether it is one of the passed roots — the
    /// separate-compilation CLI uses these to skip regenerating a dependency
    /// <c>.shmo</c> that is already up to date.
    ///
    /// <para><paramref name="warnings"/> takes the load-time warnings the
    /// consult produces (a directive that raised, a <c>use_module</c> target
    /// that is not there). Left null they go where an engine's warnings go,
    /// standard error, which is right for a CLI compiling what its user
    /// asked for; a host compiling on its own behalf passes a writer, since
    /// warnings from a library nobody is watching are not the user's
    /// business.</para>
    ///
    /// <para><paramref name="configure"/> sees the engine before the roots
    /// load (a host sets its <see cref="PrologEngine.LibrarySourceResolver"/>
    /// there). A module a bundle brought in is that bundle's and gets no
    /// object; the objects that import it record it as a library dependency
    /// (ADR-038 §4).</para>
    ///
    /// <para>A library bundle a module attaches with
    /// <c>:- ensure_loaded(bundle(Name))</c> is recorded in that module's
    /// object (ADR-075, decision 3). <paramref name="attachedLibraries"/>, when
    /// given, takes the file the consult attached for each name, which a link
    /// of these objects links against.</para>
    ///
    /// <para><paramref name="roots"/>, when given, receives the module of each
    /// root that loaded, in the order of <paramref name="rootPaths"/>.</para></summary>
    public static List<(string ModuleName, ShmoObject Object, System.DateTime SourceTimeUtc, bool IsRoot)> CompileMany(
        IReadOnlyList<string> rootPaths,
        IReadOnlyList<string> libraryDirs,
        ShmoBuildMode buildMode,
        List<ShmoCompileError> errors,
        string? dialect = null,
        System.IO.TextWriter? warnings = null,
        System.Action<PrologEngine>? configure = null,
        bool withSource = false,
        IDictionary<string, string>? attachedLibraries = null,
        List<string>? roots = null,
        IReadOnlyDictionary<string, string>? rootTexts = null)
    {
        // Strict: consult mode is how the toolchain compiles sources, so a
        // clause that does not parse fails the build (the object it would
        // land in is what everything downstream links), where the same file
        // loaded into a live engine reports it and carries on.
        var e = new PrologEngine
        {
            StrictConsultSyntax = true,
            _clausesFromBundles = new HashSet<Clause>(ReferenceEqualityComparer.Instance),
        };
        if (warnings is not null) e.Warnings = warnings;
        // ADR-076: a rebuild's roots in memory, by full path.
        if (rootTexts is not null)
            e._sourcesInMemory = rootTexts.ToDictionary(
                kv => System.IO.Path.GetFullPath(kv.Key), kv => kv.Value);
        // ADR-040: a library collection may be a non-shumway dialect. An
        // explicit dialect applies to every dir; otherwise each dir spec may
        // carry its own `dialect:path` prefix (AddLibraryDirectorySpec parses it).
        foreach (string d in libraryDirs)
            if (dialect is { Length: > 0 }) e.AddLibraryDirectory(d, dialect);
            else e.AddLibraryDirectorySpec(d);
        // Each root's own directory is an implicit library dir (the C
        // `#include "..."` rule) — added after the explicit -L dirs, which win.
        foreach (string rp in rootPaths)
            if (System.IO.Path.GetDirectoryName(
                    System.IO.Path.GetFullPath(rp)) is { Length: > 0 } ownDir)
                e.AddLibraryDirectory(ownDir);
        configure?.Invoke(e);

        var pre = new HashSet<string>(e.Modules.Keys);

        // Consult every root into the one engine. Track each root's module
        // name (its `:- module` directive, else the filename — a bare file
        // must become a named module or it would merge into `user`, which is
        // not a linkable object). The first root is the "primary" — it carries
        // any dynamic seeds no module declares (auto-promoted functors).
        var rootModules = new List<string>();
        var rootModuleSet = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (string rp in rootPaths)
        {
            // ADR-040: a root is a library of its collection's dialect as much
            // as the dependencies it pulls in, so it is read the way
            // use_module would load it (the dialect's flags, operators and
            // shim) and its module records the dialect. Read plainly, a Scryer
            // library failed on an operator only Scryer's VM declares.
            string? rootDialect = dialect is { Length: > 0 }
                ? dialect
                : e.DialectForResolvedPath(System.IO.Path.GetFullPath(rp));
            string text = e._sourcesInMemory is { } inMemory
                && inMemory.TryGetValue(System.IO.Path.GetFullPath(rp), out string? held)
                ? held : Shumway.Core.TextFile.ReadAllText(rp);
            var m = System.Text.RegularExpressions.Regex.Match(
                text, @"^\s*:-\s*module\(\s*'?([^,)'\s]+)",
                System.Text.RegularExpressions.RegexOptions.Multiline);
            string name = m.Success
                ? m.Groups[1].Value
                : System.IO.Path.GetFileNameWithoutExtension(rp);
            // use_module(library(Name)) loads the engine's own library and never
            // this file, and its module is not emitted (below): say so, rather
            // than fail with no object and no reason.
            if (LibraryBundles.IsEngineLibrary(name))
            {
                errors.Add(new ShmoCompileError(
                    $"[{name}] {name} is provided by Shumway itself: there is nothing to compile",
                    0, 0));
                continue;
            }
            if (m.Success)
                e.WithLibraryDialect(rootDialect, () => { e.ConsultFile(rp); return 0; });
            else
            {
                // ConsultString has no path: the file a directive asks about, the
                // directory the names it loads are relative to and the module's
                // source are the root's.
                string full = System.IO.Path.GetFullPath(rp);
                e._moduleSourceFile[name] = full;
                var (baseDir, loadFile) = (e._consultBaseDir, e._currentLoadFile);
                e._consultBaseDir = System.IO.Path.GetDirectoryName(full);
                e._currentLoadFile = full;
                try
                {
                    e.WithLibraryDialect(rootDialect,
                        () => { e.ConsultString($":- module('{name}').\n" + text); return 0; });
                }
                finally { (e._consultBaseDir, e._currentLoadFile) = (baseDir, loadFile); }
            }
            if (rootModuleSet.Add(name)) rootModules.Add(name);
        }
        string? primaryRoot = rootModules.Count > 0 ? rootModules[0] : null;
        roots?.AddRange(rootModules);

        // Assign each dynamic functor to exactly one owning module, so its
        // clauses are seeded once across the object set. The owner is the
        // module whose consult declared it `:- dynamic`; a functor whose
        // declarer is not emitted (auto-promoted, declared by the baked
        // prelude, or by a module a bundle brought in) goes to the primary
        // root. Of a bundle's dynamic, the root seeds only the clauses its own
        // load added: the bundle seeds the rest when it loads (ADR-038 §4).
        var dynOwner = new Dictionary<int, string>();
        var bundleDeclared = new HashSet<int>();
        foreach (int fid in e._dynStore.Functors)
        {
            string? decl = e.DynamicDeclaringModule(fid);
            // A predicate a modern module owns without having declared it
            // (asserted into it) is the module's by its name (ADR-038, amendment).
            if (decl is null && e.TryDemangleModule(fid, out string ownerByName, out _)
                && e.ModuleOwnsDynamics(ownerByName))
                decl = ownerByName;
            bool fromBundle = decl is not null && e._modulesFromBundles.Contains(decl);
            if (fromBundle) bundleDeclared.Add(fid);
            dynOwner[fid] = decl is { } d && !pre.Contains(d) && !fromBundle
                ? d
                : (primaryRoot ?? decl ?? PrologEngine.DefaultModuleName);
        }

        System.DateTime bakedTimeUtc = BakedSourceTimeUtc();

        // The engine's own libraries the consult loaded load from their own
        // bundles: every object records them as a baked dependency (the link
        // resolves against them and the bundle loads them), none is an object.
        var engineDeps = new List<ShmoLibraryDep>();
        foreach (string lib in e.LoadedEngineLibraries)
            engineDeps.Add(new ShmoLibraryDep(lib, null, Baked: true));

        // The names the modules compiled here assert. One nothing declares is
        // no dynamic of the object: the link finds the assert, and a call that
        // comes before it is of an unknown procedure, as in the consult.
        var assertedHere = new HashSet<(string? Module, int Fid)>();
        foreach (var (name, manifest) in e.Modules)
            if (!pre.Contains(name) && !e._modulesFromBundles.Contains(name))
                foreach (var c in manifest.Clauses)
                    if (c.Kind == ClauseKind.Rule)
                        PrologEngine.ScanForAssertHeads(((CompoundTerm)c.Term).Args[1], assertedHere);
        var assertedNames = new HashSet<int>();
        foreach (var (_, fid) in assertedHere) assertedNames.Add(fid);

        var results = new List<(string, ShmoObject, System.DateTime, bool)>();
        foreach (var (name, manifest) in e.Modules)
        {
            if (pre.Contains(name)) continue;
            if (LibraryBundles.IsEngineLibrary(name)) continue;
            // A root a bundle also brought in (an import cycle, a rebuild over
            // an old bundle) is still what is being compiled.
            if (e._modulesFromBundles.Contains(name) && !rootModuleSet.Contains(name)) continue;
            if (name == PrologEngine.DefaultModuleName && manifest.Clauses.Count == 0)
                continue;
            bool isRoot = rootModuleSet.Contains(name);

            var publicSet = new HashSet<PredicateRef>();
            foreach (int fid in manifest.PublicFunctors) publicSet.Add(RefOf(fid));
            var exports = new List<PredicateRef>();
            foreach (int fid in manifest.ExportFunctors) exports.Add(RefOf(fid));
            var imports = new List<ShmoImportEntry>();
            foreach (var (fid, src) in manifest.Imports)
                imports.Add(new ShmoImportEntry(RefOf(fid), src));

            // ADR-038 §4: the libraries this module loaded, for an archive
            // that leaves one out. The import table is already resolved, so
            // each carries what it gave (a filter): the linker treats an
            // unfiltered dependency as an import-all still to resolve.
            var libraryDeps = new List<ShmoLibraryDep>(engineDeps);
            foreach (string lib in manifest.ImportedModules)
            {
                if (lib == name || LibraryBundles.IsEngineLibrary(lib)) continue;
                var gave = new List<PredicateRef>();
                foreach (var (fid, src) in manifest.Imports)
                    if (src == lib) gave.Add(RefOf(fid));
                libraryDeps.Add(new ShmoLibraryDep(lib, gave, Baked: false));
            }

            // This module's own dynamic declarations, and the seeds of the
            // functors it owns (each functor seeded by exactly one module).
            var dynamicSet = new HashSet<PredicateRef>();
            foreach (int fid in manifest.DynamicFunctors) dynamicSet.Add(RefOf(fid));
            var raw = new List<Clause>(manifest.Clauses);
            // ADR-055: what this module gave user (user:Head) is, in a linked
            // program, a public of this module: global, its body still run
            // here, where the module's own qualification is redundant.
            foreach (var (fsrc, ftgt, fclause) in e._foreignClauses)
                if (ftgt == PrologEngine.DefaultModuleName && fsrc == "module:" + name)
                {
                    raw.Add(WithoutOwnQualification(fclause, name));
                    publicSet.Add(RefOf(ConsultPipeline.HeadFunctorIdOf(fclause)));
                }
            foreach (int fid in e._dynStore.Functors)
                if (dynOwner.TryGetValue(fid, out var owner) && owner == name)
                {
                    if (e._dynStore.IsImplicitOnly(fid)
                        && assertedNames.Contains(e.TryDemangleModule(fid, out _, out int asserted) ? asserted : fid))
                        continue;
                    var seeded = new List<Clause>();
                    if (e._dynStore.TryGetClauses(fid, out var dcls))
                        foreach (var c in dcls)
                            if (!e._clausesFromBundles!.Contains(c)) seeded.Add(c);
                    if (seeded.Count == 0 && bundleDeclared.Contains(fid)) continue;
                    // The object names a modern module's own dynamic bare, as
                    // it names the module's locals; the load keys it again.
                    dynamicSet.Add(RefOf(
                        e.TryDemangleModule(fid, out string om, out int bare) && om == name ? bare : fid));
                    raw.AddRange(seeded);
                }

            // This module's own operators (a `:- op` under its consult).
            // ADR-046 — the ones in its export list persist with a '*'
            // type suffix so a load re-advertises them to importers.
            var ops = new List<ShmoOperatorDef>();
            e._moduleExportedOps.TryGetValue(name, out var exportedOps);
            foreach (var (opName, prec, type) in e.ModuleOperators(name))
            {
                string tn = OpTypeName(type);
                bool exported = exportedOps is not null
                    && exportedOps.Any(x => x.Name == opName
                        && x.Precedence == prec);
                ops.Add(new ShmoOperatorDef(prec, exported ? tn + "*" : tn, opName));
            }

            var localErrors = new List<ShmoCompileError>();
            // The module's file as it is on disk, when it was asked for and
            // the load came from one. Only in a release build: the link
            // promotes a debug build's local entry points by compiling its text,
            // and the text of a module this consult built need not compile
            // alone (its hooks and operators may come from others).
            string kept = "";
            if (withSource && buildMode == ShmoBuildMode.Release
                && e._moduleSourceFile.TryGetValue(name, out string? file)
                && file is not null && System.IO.File.Exists(file))
                kept = Shumway.Core.TextFile.ReadAllText(file);
            var res = ShmoCompiler.CompileFromParts(
                name,
                source: kept,
                rawClauses: raw,
                publicSet: publicSet,
                dynamicSet: dynamicSet,
                ensureLinked: new List<PredicateRef>(),
                qualifiedRefs: new List<QualifiedPredicateRef>(),
                buildMode: buildMode,
                errors: localErrors,
                operatorDefs: ops.Count > 0 ? ops : null,
                flagSettings: e.ModuleFlags(name) is { Count: > 0 } moduleFlags ? moduleFlags : null,
                isExportQualified: manifest.IsExportQualified,
                exports: exports,
                imports: imports,
                libraryDeps: libraryDeps,
                dynamicLibraries: manifest.AttachedLibraries,
                dialect: manifest.Dialect,
                metaArgSpec: e.MetaArgSpec,
                // A Module:Goal resolves as the consult that loaded this module
                // resolves it, against the same modules: compiled to ':'/2 it
                // is a meta-call, and on the wasm tier an exit to the host
                // (atts generates one per clause of a module's get_atts).
                qualifiedResolver: e.ResolveQualifiedStatic,
                isVisibleGlobal: e.IsVisibleGlobalFunctor,
                sourceOwnsDynamics: e.ModuleOwnsDynamics,
                keepSource: withSource,
                metaPredicates: e.MetaTemplatesOf(name),
                knewItsCallees: true);
            if (res.Object is null)
            {
                foreach (var err in localErrors)
                    errors.Add(new ShmoCompileError(
                        $"[{name}] {err.Message}", err.Line, err.Column, err.File));
                continue;
            }

            System.DateTime srcTime = SourceTimeUtc(e, name, bakedTimeUtc);
            var entry = (name, res.Object, srcTime, isRoot);
            if (name == primaryRoot) results.Insert(0, entry); else results.Add(entry);
        }
        if (attachedLibraries is not null)
            foreach (var (name, path) in e._bundlesAttachedByName) attachedLibraries[name] = path;
        return results;
    }

    /// <summary>The module's source timestamp: the <c>.pl</c> it was consulted
    /// from, or — for a baked-in library / prelude / shim (no source file) —
    /// the runtime assembly holding the embedded source.</summary>
    private static System.DateTime SourceTimeUtc(PrologEngine e, string moduleName, System.DateTime bakedTimeUtc)
    {
        string? sf = e.ModuleSourceFile(moduleName);
        if (sf is { Length: > 0 })
        {
            try { if (System.IO.File.Exists(sf)) return System.IO.File.GetLastWriteTimeUtc(sf); }
            catch { /* fall through to baked */ }
        }
        return bakedTimeUtc;
    }

    /// <summary>Timestamp of the assembly whose embedded strings are the
    /// baked-in libraries' source, so a dependency with no <c>.pl</c> is dated
    /// against the runtime that produced it. <see cref="System.DateTime.UtcNow"/>
    /// as a last resort forces regeneration.</summary>
    /// <summary><paramref name="clause"/> with each body goal written
    /// <c>module:Goal</c> back to <c>Goal</c>, through the control
    /// constructs: the consult qualified it for running outside the
    /// module.</summary>
    private static Clause WithoutOwnQualification(Clause clause, string module)
    {
        if (clause.Term is not CompoundTerm { Functor: ":-", Args: [var head, var body] } rule)
            return clause;
        Term stripped = Shumway.Compiler.Parsing.GoalTreeRewrite.Apply(body,
            c => c.Args.Length == 2 && c.Functor is "," or ";" or "->" or "*->",
            g => g is CompoundTerm { Functor: ":", Args: [AtomTerm m, var inner] } && m.Name == module
                ? inner : g);
        return ReferenceEquals(stripped, body)
            ? clause
            : new Clause(clause.Kind,
                new CompoundTerm(":-", new[] { head, stripped }) { Position = rule.Position },
                clause.Position);
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "An empty location (a single-file app) falls back to the current time.")]
    private static System.DateTime BakedSourceTimeUtc()
    {
        try
        {
            string loc = typeof(PrologEngine).Assembly.Location;
            if (loc is { Length: > 0 } && System.IO.File.Exists(loc))
                return System.IO.File.GetLastWriteTimeUtc(loc);
        }
        catch { /* fall through */ }
        return System.DateTime.UtcNow;
    }

    private static PredicateRef RefOf(int fid)
    {
        var (atomId, arity) = FunctorTable.Lookup(fid);
        return new PredicateRef(AtomTable.GetById(atomId)?.Name ?? "?", arity);
    }

    private static string OpTypeName(OperatorType t) => t.ToString().ToLowerInvariant();
}
