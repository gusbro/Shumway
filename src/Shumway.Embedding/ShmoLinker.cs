using Shumway.Builtins;
using Shumway.Compiler.Il;
using Shumway.Compiler.Wam;
using Shumway.Core;

namespace Shumway.Embedding;


/// <summary>
/// Resolves a set of <see cref="ShmoObject"/>s into a deployable
/// <see cref="Bundle"/>. The linker:
/// <list type="number">
/// <item>Builds the global namespace from every object's
/// <c>:- public</c> and <c>:- dynamic</c> sets. Two objects declaring
/// the same <c>:- public</c> indicator is a hard error
/// (CLAUDE.md invariant: public predicates are globally unique).</item>
/// <item>Walks the call graph from <see cref="LinkConfig.EntryPoints"/>
/// plus every object's <c>:- ensure_linked</c> indicators
///. The unqualified edges resolve against the local module
/// first, then the union public+dynamic namespace, then builtins, then
/// the prelude.</item>
/// <item>Reports every unresolved edge as a
/// <see cref="LinkDiagnostic"/> with code <c>missing_predicate</c>
/// (error by default, warning under
/// <see cref="LinkConfig.AllowUndefined"/>).</item>
/// <item>Drops objects that no root reached (dead-code elimination) and
/// warns about each.</item>
/// <item>Emits a <see cref="Bundle"/> containing only the reached
/// objects' source + bytecode.</item>
/// </list>
/// </summary>
public static class ShmoLinker
{
    // the prelude source is a process constant, so its compiled
    // ShmoObject is too (atom interning is process-global and the linker only
    // reads the object: publics, call graph, bytecode, dynamic seeds). It used
    // to be compiled twice per link (main walk + the library pull pre-pass),
    // times every link in the process.
    private static readonly Lazy<ShmoObject> _preludeObject = new(
        () => ShmoCompiler.CompileSource(Prelude.Source),
        System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);
    internal static ShmoObject PreludeObject => _preludeObject.Value;

    // A recompile of an object starts from its clauses: what its directives
    // declared is the object's to hand over. The :- native functions here;
    // the prototypes of its :- c regions go with them (NativeDecls).
    private static HashSet<PredicateRef>? NativeSet(ShmoObject obj)
        => obj.NativeFunctions.Count == 0 ? null : new HashSet<PredicateRef>(obj.NativeFunctions);

    public static LinkResult Link(LinkConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        using var held = Shumway.Core.AtomTable.HoldCollections();
        StandardBuiltins.EnsureRegistered();
        // The engine-resident meta-builtins (assertz / asserta /
        // retract / call/N / findall / catch / etc.) are normally
        // registered the first time a PrologEngine is constructed.
        // The linker doesn't spin one up, so register them here so
        // the missing-predicate filter sees the full builtin set.
        MetaBuiltins.EnsureRegistered();

        var diagnostics = new List<LinkDiagnostic>();
        void Emit(LinkSeverity sev, string code, string msg, string? source = null)
        {
            var d = new LinkDiagnostic(sev, code, msg, source);
            diagnostics.Add(d);
            if (config.VerboseOut is not null
                && (sev != LinkSeverity.Info
                    || config.VerboseOut == Console.Error
                    || config.VerboseOut == Console.Out))
            {
                config.VerboseOut.WriteLine($"shumway-link: {sev.ToString().ToLowerInvariant()}: {msg}");
            }
        }

        // ----- 0-foreign. Reflect foreign DLLs up front -----
        // Their [PrologPredicate] indicators are "already available" and must
        // be known before the library pull pre-pass, so a library member is
        // never pulled to satisfy a reference a foreign predicate provides.
        // The names + indicators are reused by step 4b (no second reflection).
        var foreignIndicators = ReflectForeignAssemblies(
            config, Emit, out var foreignAssemblyNames);

        // ----- 0-engine. The engine's own libraries the objects import (a
        // baked use_module dependency): their publics are available as the
        // foreign ones are, and their code stays in their own bundles, which
        // loading this one loads first.
        var engineLibraries = new List<string>();
        void AddEngineLibraries(IEnumerable<ShmoObject> objs)
        {
            foreach (var obj in objs)
                foreach (var dep in obj.LibraryDeps)
                    if (dep.Baked && !engineLibraries.Contains(dep.LibName))
                    {
                        engineLibraries.Add(dep.LibName);
                        foreignIndicators.UnionWith(LibraryBundles.PublicsOf(dep.LibName));
                    }
        }
        AddEngineLibraries(config.Objects);

        // ----- 0-dynlib. ADR-075, decision 5: what the dynamic libraries the
        // inputs are linked against offer. Their modules count as provided,
        // a call the inputs leave undefined is resolved against them, and
        // what was used of each is recorded in the bundle.
        var dynlib = new DynlibRegistry(config.DynamicLibraries);
        // Decision 3: a library an input attaches with
        // `:- ensure_loaded(bundle(x))` is linked against as a --dynlib is,
        // found on the library search path, and before a dependency is
        // looked for there: a module the library has is not linked in. One
        // the link cannot find is still recorded under --allow-undefined:
        // the bundle attaches it when it loads, as the source does when it
        // is consulted.
        void AddAttachedLibraries(IEnumerable<ShmoObject> objs)
        {
            foreach (var obj in objs)
                foreach (string name in obj.DynamicLibraries)
                {
                    if (dynlib.Has(name)) continue;
                    string? path = LinkDynamicLibrary.FindByName(name, config.LibraryDirs);
                    if (path is null)
                    {
                        Emit(config.AllowUndefined ? LinkSeverity.Warning : LinkSeverity.Error,
                            "unresolved_dynamic_library",
                            $"library bundle '{name}' (attached by '{obj.ModuleName}') was not found: "
                            + $"there is no {name}.shum on the library search path (pass "
                            + "--library-dir <dir>, or give the file with --dynlib).",
                            obj.ModuleName);
                        if (config.AllowUndefined) dynlib.AddUnread(name);
                        continue;
                    }
                    try
                    {
                        dynlib.Add(new LinkDynamicLibrary(name, BundleReader.ReadFromFile(path)));
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException)
                    {
                        Emit(LinkSeverity.Error, "unreadable_dynamic_library",
                            $"library bundle {path} (attached by '{obj.ModuleName}'): {ex.Message}",
                            obj.ModuleName);
                        dynlib.AddUnread(name);
                    }
                }
        }

        // ----- 0a. Library resolution (C-archive semantics) -----
        // Explicit .shmo objects always link; .shum library members are pulled
        // in on demand, FIFO, to satisfy otherwise-unresolved references
        // (transitive, to a fixpoint). Done before the LTO unfold so the full
        // object set — explicit + pulled — goes through cross-module
        // optimization together (the resolve-then-optimize order real LTO
        // linkers use); a pulled member is optimized exactly like one passed
        // directly.
        Shumway.Compiler.Ast.Term? loadGoal = null;
        IReadOnlyList<ShmoObject> explicitObjects = config.LoadGoal is null
            ? config.Objects
            : WithLoadGoal(config, Emit, out loadGoal);
        IReadOnlyList<ShmoObject> linkInput = config.Libraries.Count == 0
            ? explicitObjects
            : PullLibraryMembers(explicitObjects, config.Libraries,
                config.EntryPoints, foreignIndicators, Emit);
        AddAttachedLibraries(linkInput);

        // ADR-038 — resolve use_module(library(X)) deps from the search path:
        // compile and link X.pl for any dependency the explicit objects / .shum
        // libraries left unprovided, transitively (C-linker order: already-provided
        // inputs win, source compilation last).
        if (config.LibraryDirs.Count > 0)
        {
            linkInput = PullLibraryDirDeps(linkInput, config.LibraryDirs, dynlib.Modules, Emit);
            AddAttachedLibraries(linkInput);
        }
        var archived = new HashSet<string>();
        foreach (var lib in config.Libraries)
            foreach (var m in lib.Members)
                archived.Add(m.ModuleName);
        archived.UnionWith(dynlib.Modules);
        linkInput = PullShimDeps(linkInput, archived, out var shimsWithoutCode, Emit);
        AddEngineLibraries(linkInput);

        // ADR-038 — a use_module(library(X)) dependency that is still unresolved
        // (X's module is not among the linked inputs, not a member of a passed
        // .shum library, and not a baked C# library) is reported here, naming the
        // library, so the user sees "library 'X' could not be resolved" rather than
        // a downstream missing-predicate error for each imported predicate.
        {
            var provided = new HashSet<string>(linkInput.Select(o => o.ModuleName));
            provided.UnionWith(archived);
            provided.UnionWith(shimsWithoutCode);
            var reportedLibs = new HashSet<string>();
            foreach (var obj in linkInput)
                foreach (var dep in obj.LibraryDeps)
                    if (!dep.Baked && !provided.Contains(dep.LibName)
                        && reportedLibs.Add(dep.LibName))
                        Emit(config.AllowUndefined ? LinkSeverity.Warning : LinkSeverity.Error,
                            "unresolved_library",
                            $"library '{dep.LibName}' (used by '{obj.ModuleName}') could not "
                            + "be resolved: it was not passed as a .shmo object, is not a "
                            + "member of a linked .shum library, and was not found on the "
                            + "library search path (pass --library-dir <dir> or set "
                            + "SHUMWAY_LIBRARY_PATH).",
                            obj.ModuleName);
        }

        // ADR-038 — resolve one-arg use_module(library(X)) (import-all) imports:
        // the compiler recorded the dependency but left the calls bare (it never
        // reads the library); the linker has the library's export surface now, so
        // it builds each importer's full import table and recompiles it so the
        // bare calls mangle to Source$pred. Two-arg filtered imports were already
        // resolved from source at compile time and pass through untouched.
        // ADR-056: and the meta-predicate declarations of the modules it calls.
        var metas = new LinkMetaTemplates();
        foreach (var e in dynlib.MetaPredicates)
            metas.Add(e.Module, e.Qualified, e.Defined, e.Templates);
        metas.AddVisible(foreignIndicators);
        metas.AddVisible(dynlib.OffersGlobal);
        linkInput = ResolveImportAllDeps(linkInput, dynlib.ExportsByModule, dynlib.ImportsByModule, metas, Emit);
        linkInput = KeepProgramNamesFromArityLibrary(linkInput, metas, Emit);

        // ----- 0. cross-module meta-wrapper unfold (the LTO pass) -----
        // V4 .shmo objects carry their raw static clauses (ClauseTerms). Detect
        // every module's wrapper templates, export the public ones globally, and
        // rewrite each module's call sites against (own locals ∪ global publics);
        // modules whose rewrite gained a CROSS-module unfold (beyond what their
        // compile-time local pass already did) are recompiled from their clause
        // terms. Runs before everything else so the reachability walk and the
        // bundle see the final call graph.
        IReadOnlyList<ShmoObject> objects = CrossModuleUnfold(
            linkInput, metas, Emit, out var ltoPublicWrappers);

        // ----- 1. Index objects, detect duplicate module names -----
        var byModule = new Dictionary<string, ShmoObject>();
        foreach (var obj in objects)
        {
            if (byModule.ContainsKey(obj.ModuleName))
            {
                // a module-less file compiles under its file's
                // base name, so this now fires only for a genuine clash:
                // two files declaring the same `:- module/1`, or two
                // module-less files with the same base name compiled from
                // different directories. The name is baked into the
                // bytecode's local mangling at compile time, so the linker
                // cannot rename one of them; the user must disambiguate.
                Emit(LinkSeverity.Error, "duplicate_module",
                    $"Module '{obj.ModuleName}' is defined in two .shmo objects. "
                    + "If neither source has a ':- module/1' directive, the module "
                    + "name is the source file's base name — rename one file or "
                    + "give it an explicit ':- module(name).' directive and recompile.",
                    obj.ModuleName);
                continue;
            }
            byModule[obj.ModuleName] = obj;
        }

        // ----- 2. Build global public + dynamic namespaces -----
        var globalPublic = new Dictionary<PredicateRef, string>();    // pred → module
        var globalDynamic = new Dictionary<PredicateRef, List<string>>(); // pred → modules
        // ADR-056: what a module with :- module/2 exports. The rest is
        // private: no entry point or startup goal promotes it.
        var exportsOf = new Dictionary<string, HashSet<PredicateRef>>();
        foreach (var obj in objects)
            if (obj.IsExportQualified && !obj.ArityCompat)
                exportsOf[obj.ModuleName] = new HashSet<PredicateRef>(obj.Exports);
        bool IsPrivate(string module, PredicateRef p)
            => exportsOf.TryGetValue(module, out var exports) && !exports.Contains(p);
        // Index each module's locally-defined indicators for quick lookup.
        var moduleDefined = new Dictionary<string, Dictionary<PredicateRef, PredicateVisibility>>();
        foreach (var obj in objects)
        {
            var localMap = new Dictionary<PredicateRef, PredicateVisibility>();
            moduleDefined[obj.ModuleName] = localMap;
            foreach (var d in obj.Defined)
            {
                localMap[d.Indicator] = d.Visibility;
                if (d.Visibility == PredicateVisibility.Public)
                {
                    if (globalPublic.TryGetValue(d.Indicator, out var existingMod)
                        && existingMod != obj.ModuleName)
                    {
                        Emit(LinkSeverity.Error, "duplicate_public",
                            $"Public predicate {d.Indicator} is declared in both "
                            + $"'{existingMod}' and '{obj.ModuleName}'.",
                            obj.ModuleName);
                    }
                    else
                    {
                        globalPublic[d.Indicator] = obj.ModuleName;
                    }
                }
                else if (d.Visibility == PredicateVisibility.Dynamic)
                {
                    // ADR-038 (amendment): a module of the modern world owns
                    // its dynamics; they are its own definitions, reached
                    // qualified, not entries of the global namespace.
                    if (obj.IsExportQualified && !obj.ArityCompat) continue;
                    if (!globalDynamic.TryGetValue(d.Indicator, out var list))
                    {
                        list = new List<string>();
                        globalDynamic[d.Indicator] = list;
                    }
                    list.Add(obj.ModuleName);
                }
            }
        }
        if (config.Library) RefuseSharedLibraryNames(objects, Emit);

        // ADR-038 — per-module import table: a bare imported indicator → the
        // export-qualified module that provides it. Used by the reachability walk
        // to reach the source module's (mangled) definition, and carried into the
        // bundle so a loaded program reconstructs its runtime import resolution.
        var moduleImports = new Dictionary<string, Dictionary<PredicateRef, string>>();
        foreach (var obj in objects)
        {
            if (obj.Imports.Count == 0) continue;
            var imp = new Dictionary<PredicateRef, string>();
            foreach (var e in obj.Imports)
                imp[e.Pred] = e.Source;
            moduleImports[obj.ModuleName] = imp;
        }

        // ----- 3. Compile the prelude as an implicit object -----
        // The prelude is always loaded at engine startup, so its
        // public predicates should resolve without the user supplying
        // a prelude.shmo on the linker command line.
        var preludeObj = PreludeObject;
        var preludePublics = new HashSet<PredicateRef>(
            preludeObj.Defined
                .Where(d => d.Visibility == PredicateVisibility.Public)
                .Select(d => d.Indicator));
        // every prelude indicator the walk resolves against, for
        // --prune-prelude's reduced bake.
        var preludeUsed = new HashSet<PredicateRef>();

        // ----- 4. Snapshot the builtin set -----
        var builtinPredicates = new HashSet<PredicateRef>();
        foreach (var b in BuiltinsRegistry.AllEntries())
            builtinPredicates.Add(new PredicateRef(b.Name, b.Arity));
        // Add the structural / engine-private goals the WAM compiler
        // emits as call targets but which never resolve against a user
        // .shmo (cuts, the synthetic launcher, fail, etc.).
        builtinPredicates.Add(new PredicateRef("true", 0));
        builtinPredicates.Add(new PredicateRef("fail", 0));
        builtinPredicates.Add(new PredicateRef("false", 0));

        // ----- 4b. Fold the foreign-DLL
        //          [PrologPredicate] indicators into the resolved builtin
        //          set. They are reflected once up front (step 0-foreign)
        //          so the library pull pre-pass already treated them as
        //          available — a library member is never pulled to satisfy
        //          a reference a foreign predicate provides. -----
        builtinPredicates.UnionWith(foreignIndicators);

        // ----- 5. Resolve roots -----
        // relax the ":- public required" rule for entry points.
        // Other Prolog engines treat the runtime goal's predicate
        // references as if the user had typed them at the top level —
        // any defined predicate, local or public, is reachable. The
        // resolution algorithm:
        //   1. Match against globalPublic / globalDynamic first
        //      (cross-module-visible).
        //   2. Else scan all modules for a local definition.
        //      0 matches → entry_not_found.
        //      1 match  → use it (entry-point local promotion).
        //      2+ matches → ambiguous_entry; lists the colliding
        //      modules so the user can qualify the entry or mark
        //      the intended definition :- public.
        var roots = new List<(string Module, PredicateRef Pred, string Origin)>();
        var reExporters = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ep in config.EntryPoints)
        {
            string? mod = ResolveEntryPointModule(ep, globalPublic, globalDynamic,
                moduleDefined, out string? ambiguityMessage);
            if (ambiguityMessage is not null)
            {
                Emit(LinkSeverity.Error, "ambiguous_entry", ambiguityMessage, null);
                continue;
            }
            if (mod is null)
            {
                Emit(LinkSeverity.Error, "entry_not_found",
                    $"Entry point {ep} is not defined in any linked .shmo.", null);
                continue;
            }
            if (IsPrivate(mod, ep))
            {
                Emit(LinkSeverity.Error, "private_entry",
                    $"Entry point {ep} is private to module '{mod}': export it from '{mod}' "
                    + "to name it as an entry.", mod);
                continue;
            }
            roots.Add((mod, ep, $"entry {ep}"));
        }
        // --goal references. Call-position refs resolve like entry points but
        // may also land on a builtin or prelude predicate (the goal is any
        // REPL-acceptable query — e.g. `time(main)`); only a reference that
        // resolves nowhere fails the link. Subterm refs are speculative
        // roots: a user predicate named anywhere in the goal term stays
        // linked (that is how `main` inside `time(main)` survives
        // reachability), anything else is ignored as data.
        foreach (var gr in config.GoalCallRefs)
        {
            string? mod = ResolveEntryPointModule(gr, globalPublic, globalDynamic,
                moduleDefined, out string? ambiguityMessage);
            if (ambiguityMessage is not null)
            {
                Emit(LinkSeverity.Error, "ambiguous_entry", ambiguityMessage, null);
                continue;
            }
            if (mod is not null && IsPrivate(mod, gr))
            {
                Emit(LinkSeverity.Error, "private_goal",
                    $"--goal calls {gr}, which is private to module '{mod}': export it from "
                    + $"'{mod}' to call it from the goal.", mod);
                continue;
            }
            if (mod is not null)
            {
                roots.Add((mod, gr, $"goal {gr}"));
                continue;
            }
            if (preludePublics.Contains(gr)) { preludeUsed.Add(gr); continue; }
            if (builtinPredicates.Contains(gr)) continue;
            Emit(config.AllowUndefined ? LinkSeverity.Warning : LinkSeverity.Error,
                "goal_not_found",
                $"--goal calls {gr}, which is not defined in any linked .shmo, "
                + "builtin, or prelude.", null);
        }
        foreach (var gr in config.GoalTermRefs)
        {
            string? mod = ResolveEntryPointModule(gr, globalPublic, globalDynamic,
                moduleDefined, out string? ambiguityMessage);
            if (mod is null)
            {
                // A speculative ref that matches locals in several modules
                // is kept in all of them — the goal may meta-call it, and
                // linking more is the safe side of speculation.
                if (ambiguityMessage is not null)
                    foreach (var (modName, defs) in moduleDefined)
                    {
                        if (defs.ContainsKey(gr))
                            roots.Add((modName, gr, $"goal term {gr}"));
                    }
                if (preludePublics.Contains(gr)) preludeUsed.Add(gr);
                continue;
            }
            roots.Add((mod, gr, $"goal term {gr}"));
        }
        foreach (var obj in objects)
        {
            foreach (var el in obj.EnsureLinked)
            {
                string? mod = ResolveDefiningModule(el, globalPublic, globalDynamic);
                if (mod is null)
                {
                    if (preludePublics.Contains(el))
                    {
                        // an ensure_linked naming a prelude
                        // predicate is exactly the escape hatch for
                        // runtime-constructed meta-calls under --prune-prelude.
                        preludeUsed.Add(el);
                        continue;
                    }
                    if (builtinPredicates.Contains(el))
                        continue;  // already-available — silently ignore.
                    Emit(config.AllowUndefined ? LinkSeverity.Warning : LinkSeverity.Error,
                        "ensure_linked_unresolved",
                        $"ensure_linked target {el} (from '{obj.ModuleName}') is not "
                        + ":- public or :- dynamic in any linked .shmo.", obj.ModuleName);
                    continue;
                }
                roots.Add((mod, el, $"ensure_linked from '{obj.ModuleName}'"));
            }
        }
        // initialization/1 goals run when the bundle loads: what they call is
        // reached from them, as from a --goal, resolved in their module first.
        foreach (var obj in objects)
            foreach (var goal in obj.InitializationGoals)
            {
                ExecutableEmitter.CollectGoalRefs(goal, out var callRefs, out var termRefs);
                foreach (var (refs, speculative) in new[] { (callRefs, false), (termRefs, true) })
                    foreach (var r in refs)
                    {
                        string why = $"initialization goal of '{obj.ModuleName}'";
                        var own = moduleDefined[obj.ModuleName];
                        var mangled = new PredicateRef(obj.ModuleName + "$" + r.Name, r.Arity);
                        if (own.ContainsKey(r)) { roots.Add((obj.ModuleName, r, why)); continue; }
                        if (own.ContainsKey(mangled)) { roots.Add((obj.ModuleName, mangled, why)); continue; }
                        if (ResolveDefiningModule(r, globalPublic, globalDynamic) is { } mod)
                        {
                            roots.Add((mod, r, why));
                            continue;
                        }
                        if (preludePublics.Contains(r)) { preludeUsed.Add(r); continue; }
                        if (speculative || builtinPredicates.Contains(r)) continue;
                        string caller = ReferenceEquals(goal, loadGoal) ? "--goal"
                            : $"An initialization goal of '{obj.ModuleName}'";
                        Emit(config.AllowUndefined ? LinkSeverity.Warning : LinkSeverity.Error,
                            "initialization_not_found",
                            $"{caller} calls {r}, which is "
                            + "not defined in any linked .shmo, builtin, or prelude.", obj.ModuleName);
                    }
            }
        // ADR-038 — an imported predicate is a declared dependency: keep the
        // source module's definition even when the only reference is a runtime
        // meta-call (which leaves no static call-graph edge). Adds a root per
        // import target — the direct-call case is already reached, so this only
        // matters for the meta-call case.
        foreach (var obj in objects)
            foreach (var imp in obj.Imports)
                if (moduleDefined.TryGetValue(imp.Source, out var srcDefs)
                    && srcDefs.ContainsKey(imp.Pred))
                    roots.Add((imp.Source, imp.Pred, $"import from '{obj.ModuleName}'"));

        // What a module imports from one that re-exports it is bound to the
        // module that defines it. The one in between stays: a goal built when
        // the program runs may name it. An object made from a consult lists it
        // with nothing imported: its imports name the module that defines them.
        foreach (var obj in objects)
            foreach (var dep in obj.LibraryDeps)
                if (byModule.TryGetValue(dep.LibName, out var between) && between.IsExportQualified)
                    foreach (var p in between.Exports)
                        if (!moduleDefined[between.ModuleName].ContainsKey(p)
                            && (dep.Filter is null || dep.Filter.Count == 0 || dep.Filter.Contains(p)))
                        {
                            reExporters.Add(between.ModuleName);
                            break;
                        }

        // public meta-wrappers stay linked even when the LTO unfold
        // removed their last static call site: a runtime-built goal may still
        // dispatch to them, and the unfold must never shrink the linked set.
        foreach (var (mod, pred) in ltoPublicWrappers)
            roots.Add((mod, pred, $"lto wrapper in '{mod}'"));
        if (config.Library)
            foreach (var obj in objects)
                foreach (var d in obj.Defined)
                    roots.Add((obj.ModuleName, d.Indicator, "library"));

        // ----- 6. Reachability walk -----
        var reached = new HashSet<(string, PredicateRef)>();
        var reachedModules = new HashSet<string>(reExporters);
        var missing = new HashSet<PredicateRef>();
        // Arity call semantics for arity-compiled modules:
        // Meta-calling an undeclared predicate is valid in Arity (it
        // simply fails when nothing was asserted, and works once
        // something is). An unresolved edge whose referencing module was
        // compiled with arity_compat and whose ShmoCallEdge.IsMeta
        // marker is set (every in-module reference sits inside a
        // meta-call argument) is deferred into pendingArityMeta instead
        // of erroring. After the walk, each pending target whose every
        // unresolved reference was such a meta edge (no direct or
        // non-arity reference put it in `missing`) is registered as an
        // implicit empty dynamic predicate — exactly as if the first
        // referencing file had declared `:- dynamic Name/Arity.` with
        // zero clauses — so the bundle gets an empty trampoline: calls
        // fail cleanly at runtime and a later assertz works through the
        // normal dynamic machinery (implicit_dynamic). A direct body
        // goal to an undefined predicate stays today's
        // missing_predicate error, even in an arity module.
        // implicitDynamics is keyed by the module the implicit
        // declaration is attributed to; folded into that module's
        // bundle-entry Defined list in step 8.
        var implicitDynamics = new Dictionary<string, List<PredicateRef>>();
        var pendingArityMeta =
            new Dictionary<PredicateRef, List<(string Module, PredicateRef Caller)>>();
        var qrefHandledModules = new HashSet<string>();
        // ADR-056: what a written M:Goal reaches, a private included. Called by
        // name from outside its module, it keeps a standalone form.
        var qualifiedTargets = new HashSet<(string Module, PredicateRef Pred)>();
        var queue = new Queue<(string Module, PredicateRef Pred)>();
        foreach (var r in roots)
            queue.Enqueue((r.Module, r.Pred));

        static bool OwnsDynamics(ShmoObject o) => o.IsExportQualified && !o.ArityCompat;

        // The predicates the clauses of the program assert, by the module
        // that has them once they do; "" for the global ones. Read when a call
        // is left undefined.
        HashSet<(string Module, int Fid)>? asserted = null;
        bool IsAsserted(string module, PredicateRef p)
        {
            asserted ??= AssertedPredicates(objects, byModule, moduleImports);
            bool owns = byModule.TryGetValue(module, out var o) && OwnsDynamics(o);
            return asserted.Contains((owns ? module : "", LinkMetaTemplates.Fid(p)));
        }

        // Null when user:p reaches something; else why it does not.
        string? WhyUserLacks(PredicateRef p)
        {
            bool global = false;
            var files = new List<string>();
            foreach (var obj in objects)
                if (!OwnsDynamics(obj) && moduleDefined[obj.ModuleName].TryGetValue(p, out var visibility))
                {
                    global |= visibility != PredicateVisibility.Local;
                    files.Add(obj.ModuleName);
                    qualifiedTargets.Add((obj.ModuleName, p));
                    queue.Enqueue((obj.ModuleName, p));
                }
            if (global || files.Count == 1) return null;
            if (files.Count > 1)
                return $"'{files[0]}' and '{files[1]}' each define {p} for themselves: one of them has to declare it :- public.";
            return IsAsserted("", p) || IsSystemPredicate(p) || foreignIndicators.Contains(p) || dynlib.TryGlobal(p)
                ? null : $"no file without a :- module/2 directive defines {p}.";
        }

        // A module in the bundle is there whole, and a goal built at run time
        // may call any predicate of it by name. So once the entries' walk is
        // done, every predicate of a module that stays is walked too, and the
        // modules those reach stay in turn: left out, the callee of a
        // predicate no entry reaches was dropped and the call failed in
        // silence. What only such a predicate calls and nothing defines is
        // reported as a warning: the link of the entries stands.
        bool keptOnly = false;
        var keptWhole = new HashSet<string>();
        LinkSeverity Undefined() => config.AllowUndefined || keptOnly ? LinkSeverity.Warning : LinkSeverity.Error;

        while (true)
        {
        while (queue.Count > 0)
        {
            var (curMod, curPred) = queue.Dequeue();
            if (!reached.Add((curMod, curPred))) continue;
            reachedModules.Add(curMod);

            // First time we touch this module: also walk its
            // module-level qualified references (Mod:Pred call sites).
            if (qrefHandledModules.Add(curMod)
                && byModule.TryGetValue(curMod, out var curObj))
            {
                foreach (var qr in curObj.QualifiedRefs)
                {
                    var target = new PredicateRef(qr.Name, qr.Arity);
                    // user is what the files without :- module/2 define, each a
                    // module of its own name here.
                    if (qr.Module == PrologEngine.DefaultModuleName && !byModule.ContainsKey(qr.Module))
                    {
                        if (WhyUserLacks(target) is not { } why) continue;
                        Emit(Undefined(),
                            "missing_predicate",
                            $"Qualified call {qr} from '{curMod}': {why}", curMod);
                        missing.Add(target);
                        continue;
                    }
                    if (!byModule.TryGetValue(qr.Module, out var qmod))
                    {
                        if (dynlib.TryQualified(qr.Module, target)) continue;
                        if (dynlib.Modules.Contains(qr.Module))
                        {
                            Emit(Undefined(),
                                "missing_predicate",
                                $"Qualified call {qr} from '{curMod}': '{qr.Module}' of a library "
                                + $"linked against does not define {target}.", curMod);
                            missing.Add(target);
                            continue;
                        }
                        Emit(Undefined(),
                            "missing_predicate",
                            $"Qualified call {qr} from '{curMod}' references a module "
                            + "that is not in the link set.", curMod);
                        missing.Add(target);
                        continue;
                    }
                    // ADR-056: qualifying is how a program reaches another
                    // module's private, so any predicate the module defines
                    // answers the call, as it does at run time.
                    if (!moduleDefined[qr.Module].ContainsKey(target))
                    {
                        if (IsAsserted(qr.Module, target)) continue;
                        // What it imports, a call qualified with it reaches too.
                        if (moduleImports.TryGetValue(qr.Module, out var theirImports)
                            && theirImports.TryGetValue(target, out var from)
                            && moduleDefined.TryGetValue(from, out var fromDefs) && fromDefs.ContainsKey(target))
                        {
                            reachedModules.Add(qr.Module);
                            qualifiedTargets.Add((from, target));
                            queue.Enqueue((from, target));
                            continue;
                        }
                        Emit(Undefined(),
                            "missing_predicate",
                            $"Qualified call {qr} from '{curMod}': '{qr.Module}' does not "
                            + $"define {target}.", curMod);
                        missing.Add(target);
                        continue;
                    }
                    qualifiedTargets.Add((qr.Module, target));
                    queue.Enqueue((qr.Module, target));
                }
            }

            if (!byModule.TryGetValue(curMod, out var modObj)) continue;
            if (!modObj.CallGraph.TryGetValue(curPred, out var edges)) continue;
            foreach (var callEdge in edges)
            {
                var edge = callEdge.Target;
                // 1) Module-local definition wins.
                if (moduleDefined[curMod].ContainsKey(edge))
                {
                    queue.Enqueue((curMod, edge));
                    continue;
                }
                // 1.5) ADR-038 — imported from an export-qualified module: reach
                // its (mangled Source$edge) definition. The bytecode already mangled
                // the call, so only reachability needs the mapping here.
                if (moduleImports.TryGetValue(curMod, out var curImports)
                    && curImports.TryGetValue(edge, out var importSrc))
                {
                    if (moduleDefined.TryGetValue(importSrc, out var srcDefs)
                        && srcDefs.ContainsKey(edge))
                    {
                        queue.Enqueue((importSrc, edge));
                        continue;
                    }
                    // Imported from an engine library baked as a module: its
                    // bundle, loaded before this one, defines Source$edge, and
                    // the call is already spelled so. Nothing here to walk.
                    if (engineLibraries.Contains(importSrc)
                        && foreignIndicators.Contains(
                            new PredicateRef(importSrc + "$" + edge.Name, edge.Arity)))
                        continue;
                    // Imported from a module of a library linked against.
                    if (dynlib.TryImport(importSrc, edge)) continue;
                }
                // 2) Global public namespace.
                if (globalPublic.TryGetValue(edge, out var defMod))
                {
                    queue.Enqueue((defMod, edge));
                    continue;
                }
                // 3) Global dynamic namespace. Walk every module that
                //    declared it dynamic — its asserted clauses (if
                //    any) may transitively call user predicates. A module
                //    that owns its dynamics does not see it (ADR-038).
                if (!OwnsDynamics(modObj) && globalDynamic.TryGetValue(edge, out var dynModules))
                {
                    foreach (var dm in dynModules)
                        queue.Enqueue((dm, edge));
                    continue;
                }
                // 4) Builtin? Always resolves.
                if (builtinPredicates.Contains(edge)) continue;
                // 5) Prelude public? Always resolves. record the
                //    indicator so --prune-prelude can bake only the reached set.
                if (preludePublics.Contains(edge)) { preludeUsed.Add(edge); continue; }
                // 5.5) Offered by a library linked against (ADR-075).
                if (dynlib.TryGlobal(edge)) continue;
                // 6) a META-marked edge from an Arity-
                //    compiled module: defer the decision. If by the end
                //    of the walk the target collected only such
                //    references (nothing put it in `missing`), it links
                //    as an implicit empty dynamic below; otherwise the
                //    direct/non-arity reference already errored.
                if (modObj.ArityCompat && callEdge.IsMeta)
                {
                    if (!pendingArityMeta.TryGetValue(edge, out var pendList))
                    {
                        pendList = new List<(string, PredicateRef)>();
                        pendingArityMeta[edge] = pendList;
                    }
                    pendList.Add((curMod, curPred));
                    continue;
                }
                // 7) One the program asserts exists from then on, and the
                //    call finds it, as when the files are consulted.
                if (IsAsserted(curMod, edge)) continue;
                // 8) Anything else is missing.
                if (missing.Add(edge))
                {
                    string unreached = keptOnly ? ", which no entry reaches" : "";
                    string? elsewhere = null;
                    if (OwnsDynamics(modObj))
                        foreach (var (other, defs) in moduleDefined)
                            if (defs.ContainsKey(edge) && !OwnsDynamics(byModule[other])) { elsewhere = other; break; }
                    // The caller as the program names it: a helper of a
                    // clause is the predicate the clause is of.
                    PredicateRef writtenIn = curPred;
                    for (int hop = 0; hop < 64 && Shumway.Core.GeneratedNames.HelperKind(writtenIn.Name) is not null; hop++)
                    {
                        PredicateRef? from = null;
                        foreach (var (caller, callees) in modObj.CallGraph)
                        {
                            foreach (var callee in callees)
                                if (callee.Target.Equals(writtenIn)) { from = caller; break; }
                            if (from is not null) break;
                        }
                        if (from is null) break;
                        writtenIn = from.Value;
                    }
                    Emit(Undefined(),
                        "missing_predicate",
                        elsewhere is null
                            ? $"Predicate {edge} (called by '{curMod}':{writtenIn}{unreached}) is not "
                              + "defined in any linked .shmo, builtin, or prelude."
                            : $"Predicate {edge} (called by '{curMod}':{writtenIn}{unreached}) is not defined in "
                              + $"module '{curMod}' and it does not import it. '{elsewhere}' defines one: "
                              + $"the module calls it as user:{edge.Name}(...).",
                        curMod);
                }
            }
        }
            // The entries' walk, or a round of this one, is done: the
            // predicates of each module that stays and was not yet taken
            // whole. A module whose initialization goals run stays too.
            keptOnly = true;
            foreach (var obj in objects)
            {
                if (!reachedModules.Contains(obj.ModuleName) && obj.InitializationGoals.Count == 0) continue;
                if (!keptWhole.Add(obj.ModuleName)) continue;
                foreach (var d in obj.Defined)
                    if (!reached.Contains((obj.ModuleName, d.Indicator)))
                        queue.Enqueue((obj.ModuleName, d.Indicator));
            }
            if (queue.Count == 0) break;
        }

        // ADR-059 (Arity amendment): what an arity program defines
        // public or dynamic under a name of the prelude is the program's.
        // Said once for each: a name either side gains later shows here.
        foreach (var obj in objects)
        {
            if (!obj.ArityCompat) continue;
            foreach (var d in obj.Defined)
                if (d.Visibility is PredicateVisibility.Public or PredicateVisibility.Dynamic
                    && preludePublics.Contains(d.Indicator))
                    Emit(LinkSeverity.Info, "replaces_engine_predicate",
                        $"{d.Indicator}: the program runs the definition in module '{obj.ModuleName}', "
                        + "the engine its own.", obj.ModuleName);
        }

        // ----- 6a-arity. implicit empty dynamics -----
        // Decide each deferred meta-only target now that every
        // unresolved reference has been seen. A target also referenced
        // directly (or from a non-arity module) is in `missing` — its
        // error already fired; skip it. Otherwise register the target as
        // an empty dynamic attributed to the first referencing module
        // (multiple arity modules meta-referencing the same target get
        // exactly one registration). An empty dynamic has no clauses and
        // no call graph, so registering after the walk adds no
        // reachability; marking it reached + Dynamic in moduleDefined
        // makes it a prune seed in step 6b exactly like a declared
        // dynamic (dynamics keep a by-name-callable standalone form).
        // What a module in the bundle asserts clauses to: the program fills
        // such a predicate as it runs, it did not leave it undeclared.
        var assertedIn = new Dictionary<PredicateRef, string>();
        foreach (var obj in objects)
            if (reachedModules.Contains(obj.ModuleName))
                foreach (var p in obj.Asserted) assertedIn.TryAdd(p, obj.ModuleName);
        foreach (var (target, refs) in pendingArityMeta)
        {
            if (missing.Contains(target)) continue;
            string ownerMod = refs[0].Module;
            moduleDefined[ownerMod][target] = PredicateVisibility.Dynamic;
            if (!globalDynamic.TryGetValue(target, out var implList))
            {
                implList = new List<string>();
                globalDynamic[target] = implList;
            }
            implList.Add(ownerMod);
            if (!implicitDynamics.TryGetValue(ownerMod, out var perMod))
            {
                perMod = new List<PredicateRef>();
                implicitDynamics[ownerMod] = perMod;
            }
            perMod.Add(target);
            reached.Add((ownerMod, target));
            // One the program asserts is said as a note. One nothing defines,
            // declares or asserts may be a name written wrong: a warning.
            if (assertedIn.TryGetValue(target, out var asserter))
                Emit(LinkSeverity.Info, "arity_implicit_dynamic",
                    $"arity: {target} gets its clauses as the program runs (asserted in '{asserter}', "
                    + $"meta-called from '{ownerMod}'); linked as dynamic.", ownerMod);
            else
                Emit(LinkSeverity.Warning, "arity_implicit_dynamic",
                    $"arity: {target} is not defined, declared or asserted in the program. '{ownerMod}' "
                    + "passes it as a goal (to findall/3, call/1 or the like), so it is linked as a "
                    + "predicate with no clauses. Define it, or declare it with ':- extrn "
                    + $"{target}:interp.' if its clauses come as the program runs.", ownerMod);
        }

        // ----- 6b. Stage 9 (dead-region elimination) seed set -----
        // The predicates that must keep a standalone (trampoline-callable) form because
        // they are callable by name from outside a region's br-absorption. This is what
        // the linker will feed to RegionReachability once the bundle is region-compiled
        // (Stage 9b); for now we compute + report + expose it. A soundness
        // over-approximation, never under.
        var stage9Seeds = ComputeExternallyReachableSeeds(
            roots.Select(r => (r.Module, r.Pred)).Concat(qualifiedTargets), reached, moduleDefined);
        Emit(LinkSeverity.Info, "prune_seeds",
            $"code pruning: {stage9Seeds.Count} of {reached.Count} reached predicate(s) "
            + "are callable by name from outside and keep a standalone compiled form.");

        // ----- 6c. Stage 9 dead-region analysis (dry-run report only) -----
        // The fid bridge: decode the reached modules into CompiledPredicates (their
        // functor ids + call graph, interned consistently in the global tables), resolve
        // the (module, PredicateRef) seeds to functor ids, and run the dead-region
        // reachability. The prune set is `absorbedOnly` = fullReachable − regionReachable
        // (live but reached only as a br-member of a live region) — never the unreachable
        // / dead-code bucket, so a meta-call-only predicate (absorbed by nothing, appears
        // unreachable) is kept (the prune rule that avoids hardening ensure_linked).
        //
        // §9d: this is an approximation (it decodes only each module's own .shmo bytecode).
        // The applied prune is computed inside BundleWriter.CompileEntryToIl over the warm-up
        // engine's exact calleeMap (user module + prelude + every reached callee), so the
        // absorbed-only set matches the real region membership and a meta-callable absorbed
        // predicate keeps its standalone form. Gated on --prune-report so a plain IL link
        // doesn't print per-module figures that diverge from what actually ships.
        var stage9PrunableFids = new HashSet<int>();
        var stage9ForcedRoots = new HashSet<int>();
        if (config.RegionPruneReport)
        {
            var predicates = new Dictionary<int, CompiledPredicate>();
            // Each predicate's literal ids index its own module's pools.
            var pools = new Dictionary<int, IlPredicateCompiler.LiteralPoolSet>();
            foreach (var obj in objects)
            {
                if (!reachedModules.Contains(obj.ModuleName) || obj.Bytecode.Length == 0) continue;
                var decoded = CompiledModuleCodec.Decode(obj.Bytecode);
                var modulePools = new IlPredicateCompiler.LiteralPoolSet(
                    decoded.FloatLiterals, decoded.ImageLiterals, decoded.StringLiterals);
                foreach (var p in decoded.Predicates)
                {
                    predicates[p.FunctorId] = p;
                    pools[p.FunctorId] = modulePools;
                }
            }
            if (predicates.Count > 0)
            {
                var byName = new Dictionary<(string, int), int>();
                foreach (int fid in predicates.Keys)
                {
                    var (atomId, arity) = FunctorTable.Lookup(fid);
                    byName[(AtomTable.GetById(atomId)?.Name ?? "", arity)] = fid;
                }
                var seedFids = ResolveSeedFids(stage9Seeds, byName);
                var ic = new IlPredicateCompiler();
                IlPredicateCompiler.LiteralPoolSet PoolsOf(int fid) => pools.TryGetValue(fid, out var set) ? set : default;
                ic.WarmRegionCosts(predicates, PoolsOf);

                // Stage 9c: cost-based root selection. Promote shared members to their own
                // roots (excluded from absorption) to cut inter-root duplication; passed
                // to the region-membership probe as `extraExcluded`. minSaving (bytes)
                // tunes the trade-off — env-overridable for measurement.
                // Default 64 B: measured Blint optimum — below it (e.g. 0) over-promotes
                // tiny shared predicates whose trampolines cost more than the dedup saving
                // (100 roots / 925 KB vs 86 / 914 KB at 64). Env-overridable.
                long minSaving = long.TryParse(
                    Environment.GetEnvironmentVariable("SHUMWAY_REGION_ROOT_MINSAVE"), out var ms)
                    ? ms : 64;
                stage9ForcedRoots = RegionRootSelector.ComputeForcedRoots(
                    predicates.Keys,
                    (f, ex) => ic.RegionMemberFids(predicates[f], predicates, ex, PoolsOf),
                    f => predicates.TryGetValue(f, out var p) ? p.Bytecode.Length : 0,
                    minSaving);
                if (stage9ForcedRoots.Count > 0)
                    Emit(LinkSeverity.Info, "prune_roots",
                        $"prune analysis: {stage9ForcedRoots.Count} shared predicate(s) "
                        + "get their own compiled method instead of being duplicated "
                        + $"into callers (min saving {minSaving} bytes).");

                // Region-aware reachability (intra-region calls are br, don't reach the
                // standalone) vs plain reachability (every call trampolines). The
                // difference is the predicates that are live but only reached as absorbed
                // members — the genuine region-prune benefit; predicates in neither set
                // are ordinary dead code (droppable independently of regions). Both honour
                // the Stage-9c promotions via `extraExcluded`.
                var regionReachable = RegionReachability.TrampolineReachable(
                    predicates, seedFids,
                    fid => ic.RegionMemberFids(predicates[fid], predicates, stage9ForcedRoots, PoolsOf));
                var fullReachable = RegionReachability.TrampolineReachable(
                    predicates, seedFids, fid => new[] { fid });
                foreach (int f in fullReachable)
                    if (!regionReachable.Contains(f)) stage9PrunableFids.Add(f);
                int deadCode = predicates.Count - fullReachable.Count;
                Emit(LinkSeverity.Info, "prune_analysis",
                    $"prune analysis: of {predicates.Count} compiled predicates, "
                    + $"{stage9PrunableFids.Count} are only called from inside shared "
                    + $"methods (standalone form prunable) and {deadCode} are unreachable "
                    + $"— {stage9PrunableFids.Count + deadCode} prunable standalone forms "
                    + $"(from {seedFids.Count} entry seeds).");
            }
        }

        // A module's initialization goals run when the bundle loads, so the
        // module stays whatever its goals reach (a goal of builtins alone).
        foreach (var obj in objects)
            if (obj.InitializationGoals.Count > 0) reachedModules.Add(obj.ModuleName);

        // ----- 7. Unreachable modules → warning + drop -----
        var unreachable = new List<string>();
        foreach (var obj in objects)
        {
            if (reachedModules.Contains(obj.ModuleName)) continue;
            unreachable.Add(obj.ModuleName);
            Emit(LinkSeverity.Warning, "unreachable_module",
                $"Module '{obj.ModuleName}' is not reachable from any entry / "
                + "ensure_linked / qualified-ref root and was dropped from the bundle.",
                obj.ModuleName);
        }

        // ----- 7b. Opt-in shadow report (--warn-shadow) -----
        // A linked module's local predicate sharing an indicator with another
        // linked module's public — the C `static`-shadows-global shape. Legal
        // (the local wins inside its own module), so a warning only on
        // request; the --map file always lists these (ShmoBundleMap).
        if (config.WarnShadow)
        {
            foreach (string mod in reachedModules)
            {
                if (!moduleDefined.TryGetValue(mod, out var defs)) continue;
                foreach (var (pred, vis) in defs)
                {
                    if (vis != PredicateVisibility.Local) continue;
                    if (globalPublic.TryGetValue(pred, out string? owner) && owner != mod)
                        Emit(LinkSeverity.Warning, "local_shadows_public",
                            $"local {pred} in '{mod}' shadows the public {pred} "
                            + $"exported by '{owner}' (inside '{mod}' the local wins).",
                            mod);
                }
            }
        }

        // ----- 8. Decide success and build bundle -----
        bool hasErrors = diagnostics.Any(d => d.Severity == LinkSeverity.Error);
        bool success = !hasErrors;
        Bundle? bundle = null;
        byte[]? bytes = null;
        if (success || config.AllowUndefined)
        {
            // gather per-module entry-point promotions. When
            // an --entry pred/N was satisfied by a local definition in
            // module M (no `:- public pred/N` in the source), prepend
            // `:- public pred/N.` to that module's bundled source so
            // the LoadBundle path's ConsultString sees it as public —
            // otherwise the engine's query-time mangling would target
            // M$pred/N while the bare-name query types pred/N and the
            // dispatcher misses. Also null out the precompiled
            // bytecode for those modules: the .shmo bytecode was
            // compiled with pred/N as local (mangled), so it would
            // disagree with the now-public consult result. LoadBundle
            // re-consults the augmented source; one-time cost at load
            // in exchange for correctness without an alias mechanism
            // in the engine.
            var promotionsByModule = new Dictionary<string, List<PredicateRef>>();
            // Entry points and the startup goal's directly-called predicates
            // (--goal): a `-g main` whose `main` is a module-local predicate must
            // be promoted to callable-by-name too, or the bare startup goal raises
            // existence_error (the goal runs in the query/user context, where the
            // mangled module$name is invisible).
            foreach (var ep in config.EntryPoints.Concat(config.GoalCallRefs))
            {
                // Public/dynamic entries don't need promotion.
                if (globalPublic.ContainsKey(ep)) continue;
                if (globalDynamic.ContainsKey(ep)) continue;
                // Find the module the resolver actually picked (which
                // was the unique local-defining module — ambiguity
                // would have errored above).
                foreach (var (modName, defs) in moduleDefined)
                {
                    if (defs.ContainsKey(ep))
                    {
                        if (IsPrivate(modName, ep)) break;   // refused above
                        if (!promotionsByModule.TryGetValue(modName, out var list))
                        {
                            list = new List<PredicateRef>();
                            promotionsByModule[modName] = list;
                        }
                        list.Add(ep);
                        break;
                    }
                }
            }

            // Stable order: the linker preserves the order objects came
            // in, but drops the unreachable ones.
            var entries = new List<BundleEntry>();
            foreach (var obj in objects)
            {
                if (!reachedModules.Contains(obj.ModuleName)) continue;
                // --strip drops the text and the clause terms, and a debug build is
                // compiled again as release: its code carries source positions as
                // well. A release object's text is carried as it was written; a
                // debuggable one's gets, at its end, the declarations a load outside
                // a debug session needs when it consults the text (BundleLoader),
                // which move no line.
                string entrySource = config.StripSource ? "" : obj.Source;
                byte[]? entryBytecode = obj.Bytecode.Length > 0 ? obj.Bytecode : null;
                bool asRelease = config.StripSource && !string.IsNullOrEmpty(obj.Source)
                    && obj.BuildMode != ShmoBuildMode.Release;

                // A local entry point becomes public, so its head is its plain name:
                // what `--goal main` and a call/N at run time look for. The object is
                // compiled again with it, and entryDefined below says so too.
                HashSet<PredicateRef>? promotedToPublic = null;
                promotionsByModule.TryGetValue(obj.ModuleName, out var promoted);
                if (asRelease || promoted is not null)
                {
                    var robj = Recompile(obj, ClausesOf(obj), obj.Imports, metas, out int errors, promoted,
                        asRelease ? ShmoBuildMode.Release : null);
                    if (robj is not null)
                    {
                        entryBytecode = robj.Bytecode.Length > 0 ? robj.Bytecode : null;
                        if (promoted is not null) promotedToPublic = new HashSet<PredicateRef>(promoted);
                        if (promoted is not null && obj.BuildMode == ShmoBuildMode.Debuggable
                            && entrySource.Length > 0)
                        {
                            // ADR-035: after the source, never before it, or every
                            // stop site would name another line.
                            var sb = new System.Text.StringBuilder(entrySource);
                            if (entrySource[^1] != '\n') sb.Append('\n');
                            foreach (var pr in promoted)
                                sb.Append(":- public ").Append(pr.Name).Append('/')
                                  .Append(pr.Arity).Append(".\n");
                            entrySource = sb.ToString();
                        }
                    }
                    else if (promoted is not null)
                        Emit(LinkSeverity.Warning, "entry_promotion_failed",
                            $"module {obj.ModuleName}: its entry point(s) could not be made "
                            + $"public ({errors} error(s)); the entry goal may raise "
                            + "existence_error.", obj.ModuleName);
                    else
                        Emit(LinkSeverity.Warning, "strip_recompile_failed",
                            $"module {obj.ModuleName}: could not be compiled again as release "
                            + $"({errors} error(s)); its debug code goes in the bundle.",
                            obj.ModuleName);
                }

                // fold the implicit empty dynamics this
                // (arity-compiled) module's unresolved references created
                // into its Defined list, exactly as a source-level
                // `:- dynamic Name/Arity.` with zero clauses would have:
                // the source-less LoadBundle path registers each as a
                // dynamic functor with an empty clause list, and query
                // setup emits the fail-only stub trampoline. A clauseless
                // dynamic declaration adds no bytecode, so the entry's
                // CompiledBytecode is untouched.
                IReadOnlyList<ShmoDefinedPredicate> entryDefined = obj.Defined;
                // Entry-point promotion (above): mark the
                // promoted predicates Public so LoadEntryFromBytecode registers
                // them un-mangled, consistent with the recompiled bare-head
                // bytecode.
                if (promotedToPublic is not null)
                {
                    var redef = new List<ShmoDefinedPredicate>(entryDefined.Count);
                    foreach (var d in entryDefined)
                        redef.Add(promotedToPublic.Contains(d.Indicator)
                            ? new ShmoDefinedPredicate(d.Indicator, PredicateVisibility.Public)
                            : d);
                    entryDefined = redef;
                }
                if (implicitDynamics.TryGetValue(obj.ModuleName, out var implicits)
                    && implicits.Count > 0)
                {
                    var augmentedDefined = new List<ShmoDefinedPredicate>(entryDefined);
                    foreach (var p in implicits)
                        augmentedDefined.Add(new ShmoDefinedPredicate(
                            p, PredicateVisibility.Dynamic));
                    entryDefined = augmentedDefined;
                    // Appended, as the `:- public` lines are: a prepend would move
                    // every clause off the lines its stop sites name.
                    if (obj.BuildMode == ShmoBuildMode.Debuggable && entrySource.Length > 0)
                    {
                        var dsb = new System.Text.StringBuilder(entrySource);
                        if (entrySource[^1] != '\n') dsb.Append('\n');
                        foreach (var p in implicits)
                            dsb.Append(":- dynamic ").Append(p.Name).Append('/')
                               .Append(p.Arity).Append(".\n");
                        entrySource = dsb.ToString();
                    }
                }

                entries.Add(new BundleEntry(
                    moduleName: obj.ModuleName,
                    source: entrySource,
                    compiledBytecode: entryBytecode,
                    compiledIl: null,
                    defined: entryDefined,
                    dynamicSeeds: obj.DynamicSeeds,
                    nativeBlocks: obj.NativeBlocks,
                    nativeFunctions: obj.NativeFunctions,
                    nativeDecls: obj.NativeDecls,
                    operators: obj.Operators,
                    flags: obj.Flags,
                    initializationGoals: obj.InitializationGoals,
                    isExportQualified: obj.IsExportQualified,
                    exports: obj.Exports,
                    imports: obj.Imports,
                    dialect: obj.Dialect,
                    metaPredicates: obj.MetaPredicates,
                    // What clause/2 and listing/1 read of a module loaded from
                    // its code, which every entry with code is; --strip drops them.
                    clauseTerms: config.StripSource ? null : obj.ClauseTerms));
            }
            // Bake the precompiled prelude so a bare-loaded engine
            // (PrologEngine.FromBundle / the generated --exe) gets it without
            // parsing + compiling the ~780-line prelude at startup. Source-
            // stripped (CompiledBytecode + Defined), so --with-compiled-il also
            // IL-compiles it via the per-entry path. A normal engine that
            // already has the prelude drops this entry on load.
            if (config.BakePrelude)
            {
                var bakedPrelude = preludeObj;
                if (config.PrunePrelude)
                {
                    // close the used set over the prelude's own
                    // call graph (helpers and prelude-internal callees are
                    // traversed; the clause filter naturally keeps only
                    // source-level heads — synthesized helpers regenerate in
                    // the reduced compile). Dynamic-seed heads are always kept:
                    // asserted-at-runtime prelude state must stay available.
                    var keep = new HashSet<PredicateRef>(preludeUsed);
                    foreach (var seed in preludeObj.DynamicSeeds)
                        keep.Add(seed.Indicator);
                    // Engine-infrastructure prelude predicates are always kept:
                    // the engine dispatches them by name at runtime with no
                    // static reference the walk could see — the
                    // runtime meta-call helpers ('$call_conj'/'$call_disj'/
                    // '$call_arrow'/'$call_neg', conjured by DispatchCall and
                    // the IL meta-call helper for runtime compound goals) and
                    // the variable-goal fallbacks of the control builtins,
                    // which any query may need regardless of the linked
                    // program (catch(G, ...) with G bound at runtime resolves
                    // to the prelude catch/3). '$catch_run'/1 is referenced by
                    // catch/3 as data only (a constructed recovery goal — the
                    // reason it is :- public), so the call-graph closure cannot
                    // see it: kept explicitly. Statically-referenced
                    // infrastructure (the '$tbl_*' tabling driver a ':- table'
                    // transform emits calls to) is already covered by the
                    // reachability walk.
                    keep.Add(new PredicateRef("$call_conj", 3));
                    keep.Add(new PredicateRef("$call_disj", 3));
                    keep.Add(new PredicateRef("$call_arrow", 3));
                    keep.Add(new PredicateRef("$call_neg", 1));
                    keep.Add(new PredicateRef("$call_ifthen", 3));
                    keep.Add(new PredicateRef("$call_ifthenelse", 4));
                    keep.Add(new PredicateRef("$catch_run", 1));
                    keep.Add(new PredicateRef("catch", 3));
                    keep.Add(new PredicateRef("forall", 2));
                    keep.Add(new PredicateRef("once", 1));
                    keep.Add(new PredicateRef("ignore", 1));
                    var work = new Queue<PredicateRef>(keep);
                    while (work.Count > 0)
                    {
                        var cur = work.Dequeue();
                        if (!preludeObj.CallGraph.TryGetValue(cur, out var edges)) continue;
                        foreach (var edgeRef in edges)
                            if (keep.Add(edgeRef.Target))
                                work.Enqueue(edgeRef.Target);
                    }
                    bakedPrelude = ShmoCompiler.CompileSource(
                        Prelude.Source, clauseFilter: keep.Contains);
                    Emit(LinkSeverity.Info, "prelude_pruned",
                        $"pruned the baked prelude to {bakedPrelude.Defined.Count} of "
                        + $"{preludeObj.Defined.Count} predicates "
                        + $"({bakedPrelude.Bytecode.Length:N0} of {preludeObj.Bytecode.Length:N0} "
                        + "bytecode bytes). Runtime-constructed goals naming unreached "
                        + "prelude predicates raise existence_error — declare them "
                        + ":- ensure_linked to keep them.");
                }
                entries.Add(new BundleEntry(
                    moduleName: bakedPrelude.ModuleName,
                    source: "",
                    compiledBytecode: bakedPrelude.Bytecode,
                    compiledIl: null,
                    defined: bakedPrelude.Defined,
                    dynamicSeeds: bakedPrelude.DynamicSeeds));
                Emit(LinkSeverity.Info, "prelude_baked",
                    "baked the precompiled prelude into the bundle "
                    + "(bare-load startup skips prelude compilation).");
            }
            // the "stripped_bundle" warning is gone —
            // stripped bundles dispatch correctly via the
            // source-less LoadBundle path.
            var nativeLibNames = config.NativeLibraries
                .Select(p => System.IO.Path.GetFileName(p)).ToList();
            bundle = new Bundle(entries, foreignAssemblyNames, snapshot: null,
                archiveMembers: null, nativeLibraries: nativeLibNames,
                // any Arity module makes the whole program expect
                // Arity call semantics at runtime (unknown=fail).
                arityCompat: objects.Any(o => o.ArityCompat),
                engineLibraries: engineLibraries,
                dynamicLibraries: dynlib.Record())
            {
                Recipe = config.Recipe ?? new BundleRecipe { Tool = "shumway-link" },
            };
            // --with-compiled-il routes the bundle through
            // BundleWriter.ToBytes, which (under includeCompiledIl=true)
            // runs PersistedIlBuilder per entry to materialise IL for
            // every eligible predicate. The resulting bytes carry the
            // IL .dll alongside the bytecode blob. Default path is the
            // linker's direct SerialiseBundle (no IL emit at link time).
            // BundleWriter still validates via a sub-engine ConsultString;
            // the linker has already done the heavy lifting so a failure
            // here is a real bug, not an operator-ordering quirk.
            // Stage 10: --dump-il has no IL to dump unless the bundle builds it, so it
            // implies --with-compiled-il (the dump fires from inside the persisted build).
            bool buildsIl = config.IncludeCompiledIl || config.DumpIlPath is not null;
            if (buildsIl && !Shumway.Core.RuntimeCaps.SupportsRuntimeCodegen)
                Emit(LinkSeverity.Warning, "no_compiled_il",
                    "compiled IL is built with Reflection.Emit, which this runtime (Native AOT) "
                    + "does not have: the bundle carries bytecode only.");
            if (buildsIl && Shumway.Core.RuntimeCaps.SupportsRuntimeCodegen)
            {
                // Stage 9b-3: region-prune region-compiles the bundle (so absorbed
                // members live inside region methods) and skips emitting a standalone IL
                // method for each absorbed-only predicate. The
                // region-compile decision for the persisted build lives in
                // BundleWriter.CompileEntryToIl (region iff pruning), so the linker no
                // longer toggles RegionCompile here.
                var savedForcedRoots = Shumway.Compiler.Il.IlPredicateCompiler.RegionForcedRootFids;
                // Stage 10: route the persisted-IL emit's per-method dump (FinishPersistedEmit)
                // to --dump-il, so the dump is exactly the IL this bundle ships — post-prune,
                // region mode + forced roots when the prune is on (the default).
                var savedIlDump = Shumway.Compiler.Il.IlPredicateCompiler.IlDumpPath;
                if (config.DumpIlPath is not null)
                {
                    Shumway.Compiler.Il.IlPredicateCompiler.IlDumpPath = config.DumpIlPath;
                    File.AppendAllText(config.DumpIlPath,
                        $";;; ===== shumway-link IL dump (regionPrune={config.RegionPrune}, "
                        + $"stripWam={config.StripWam}) =====\n");
                }
                try
                {
                    // Stage 9d: the prune (absorbed-only set + Stage-9c root selection) is
                    // computed inside BundleWriter.CompileEntryToIl, over the warm-up
                    // engine's exact calleeMap (user module + prelude + every reached
                    // callee) — the same set the IL compile uses. We pass it the seeds (the
                    // externally-reachable by-name-callable predicates); it resolves them to
                    // functor ids and installs the forced roots per entry. The step-6c
                    // computation above is now just the dry-run report (a per-module
                    // approximation), not the applied prune.
                    bytes = BundleWriter.ToBytes(bundle,
                        includeCompiledBytecode: true,
                        includeCompiledIl: true,
                        stripWam: config.StripWam,
                        regionPruneSeeds: config.RegionPrune ? stage9Seeds : null);
                }
                finally
                {
                    Shumway.Compiler.Il.IlPredicateCompiler.RegionForcedRootFids = savedForcedRoots;
                    Shumway.Compiler.Il.IlPredicateCompiler.IlDumpPath = savedIlDump;
                }
                if (config.DumpIlPath is not null)
                    Emit(LinkSeverity.Info, "dump_il",
                        $"IL dump -> {config.DumpIlPath} (the shipped Tier-1 IL).");
                // Re-read the bytes so the in-memory Bundle reflects
                // the persisted-IL slots the writer populated.
                bundle = BundleReader.FromBytes(bytes);
            }
            else
            {
                // Skip the bundle writer's own validate-by-consult pass:
                // the linker has already done the heavy lifting (call-
                // graph checks, missing-predicate reporting), and a
                // sub-engine ConsultString on a multi-module link can
                // fail for reasons (operator ordering, prelude
                // assumptions) that the linker shouldn't second-guess.
                bytes = SerialiseBundle(bundle);
            }

            // The bundle's wasm tier (--wasm): baked from the bundle as it
            // ships, and serialised again with the module in its trailer.
            if (config.WasmBaker is not null)
            {
                if (config.StripWam)
                {
                    Emit(LinkSeverity.Error, "wasm_needs_wam",
                        "--wasm needs the bytecode --strip-wam drops: a bundle's wasm "
                        + "module resumes into it at every choice point and builtin.");
                    success = false;
                }
                else
                {
                    var modules = config.WasmBaker(bundle);
                    if (modules.Count > 0)
                    {
                        bundle = bundle.WithWasmModules(modules);
                        bytes = SerialiseBundle(bundle);
                        long size = 0;
                        foreach (var module in modules) size += module.Length;
                        Emit(LinkSeverity.Info, "wasm_module",
                            modules.Count == 1
                                ? $"wasm module: {size} bytes."
                                : $"wasm modules: {modules.Count}, {size} bytes.");
                    }
                    else
                        Emit(LinkSeverity.Warning, "wasm_module",
                            "--wasm: no predicate compiled; the bundle carries no wasm module.");
                }
            }

            // Stage 10: dump the WAM each entry actually ships — its final
            // CompiledBytecode, after any --strip-wam / region prune (the IL branch
            // re-read `bundle` from the post-strip bytes above).
            if (config.DumpWamPath is not null)
            {
                DumpBundleWam(bundle, config.DumpWamPath);
                Emit(LinkSeverity.Info, "dump_wam",
                    $"WAM dump -> {config.DumpWamPath} (the shipped Tier-0 bytecode).");
            }
        }

        if (success && config.NativeExportsPath is not null)
        {
            // Of every predicate in the bundle, not of what the entries
            // reach: a goal built at run time calls any of them.
            var exports = NativeExportsOf(linkInput, reached);
            var text = new System.Text.StringBuilder();
            text.Append("; what the native library exports for the linked program's blocks").Append('\n');
            foreach (string line in exports) text.Append(line).Append('\n');
            System.IO.File.WriteAllText(config.NativeExportsPath, text.ToString());
            Emit(LinkSeverity.Info, "native_exports",
                $"{exports.Count} native export(s) -> {config.NativeExportsPath}.");
        }

        var reachedList = reached.Select(r => r.Item2).Distinct().ToList();
        var seedList = stage9Seeds
            .Select(s => new QualifiedPredicateRef(s.Module, s.Pred.Name, s.Pred.Arity))
            .ToList();
        return new LinkResult(
            success: success,
            bundle: bundle,
            bytes: bytes,
            diagnostics: diagnostics,
            reachedPredicates: reachedList,
            reachedModules: reachedModules.ToList(),
            unreachableModules: unreachable,
            missingPredicates: missing.ToList(),
            externallyReachableSeeds: seedList,
            linkedObjects: linkInput);
    }

    /// <summary>Stage 9 (dead-region elimination): the externally-reachable seed set —
    /// the reached predicates that must keep a standalone (trampoline-callable) form
    /// because they are callable by name from outside a region's <c>br</c>-absorption,
    /// so the dead-region prune must never drop them. The set:
    /// <list type="bullet">
    ///   <item>the entry-point and <c>:- ensure_linked</c> roots, and every
    ///     predicate a written <c>M:Goal</c> reaches, a private included
    ///     (<paramref name="reachedRoots"/>): invoked by name at run time;</item>
    ///   <item>every reached public predicate — the global namespace; another module or
    ///     the embedding host can call it by name;</item>
    ///   <item>every reached dynamic predicate — called by name + asserted/retracted, and
    ///     never region-compiled (<c>enter_dynamic</c>). This includes <c>:- visible</c>,
    ///     which the compiler records as <see cref="PredicateVisibility.Dynamic"/>
    ///     (its Arity-Prolog alias).</item>
    /// </list>
    /// A soundness over-approximation (keep too much, never prune something needed). This
    /// is the set the linker passes as <c>RegionReachability.TrampolineReachable</c>'s
    /// <c>externallyReachable</c> argument once the bundle is region-compiled. Pure;
    /// public for direct testing.</summary>
    public static HashSet<(string Module, PredicateRef Pred)> ComputeExternallyReachableSeeds(
        IEnumerable<(string Module, PredicateRef Pred)> reachedRoots,
        IEnumerable<(string Module, PredicateRef Pred)> reached,
        IReadOnlyDictionary<string, Dictionary<PredicateRef, PredicateVisibility>> moduleDefined)
    {
        var seeds = new HashSet<(string, PredicateRef)>();
        foreach (var r in reachedRoots) seeds.Add(r);   // entry / ensure_linked roots
        foreach (var (mod, pred) in reached)
            if (moduleDefined.TryGetValue(mod, out var defs)
                && defs.TryGetValue(pred, out var vis)
                && vis is PredicateVisibility.Public or PredicateVisibility.Dynamic)
                seeds.Add((mod, pred));
        return seeds;
    }

    /// <summary>the cross-module meta-wrapper unfold (LTO pass).
    /// Decodes each V4 module's raw clause terms, detects wrapper templates
    /// (<see cref="Shumway.Compiler.Parsing.MetaWrapperUnfold"/>), exports the
    /// public ones into a global registry, and rewrites every module against
    /// (own locals ∪ global publics) — locals shadow publics, matching call
    /// resolution. A module is recompiled (from its clause terms, via
    /// <see cref="ShmoCompiler.CompileFromParts"/>) only when the cross-module
    /// part contributed a rewrite its compile-time local unfold
    /// didn't already produce — detected per clause: full-rewrite changed it
    /// while local-only left it alone. (A clause with both a local and a cross
    /// site in it is conservatively skipped — the cross site keeps calling the
    /// public wrapper, which is correct, just un-optimized.) Wrapper modules
    /// themselves are never modified; their standalone predicates remain for
    /// runtime-built goals. Pre-V4 objects (no clause terms) pass through
    /// untouched — they neither export wrappers nor get rewritten.</summary>
    /// <param name="publicWrappers">Out — every public wrapper detected, as
    /// (definingModule, indicator). The caller adds these to the reachability
    /// roots: unfolding can remove the last static call to a wrapper, but a
    /// runtime-built goal (<c>call/1</c>, <c>=..</c>) may still dispatch to it
    /// (the lesson) — the unfold must optimize call sites, never
    /// shrink the linked set. Over-keeps (wrappers whose every site stayed
    /// un-unfolded are roots too) — sound and tiny.</param>
    private static IReadOnlyList<ShmoObject> CrossModuleUnfold(
        IReadOnlyList<ShmoObject> objects,
        LinkMetaTemplates metas,
        Action<LinkSeverity, string, string, string?> emit,
        out List<(string Module, PredicateRef Pred)> publicWrappers)
    {
        publicWrappers = new List<(string, PredicateRef)>();
        // Decode each module's raw static clauses (the V4 LTO channel).
        var decoded = new Dictionary<string, List<Shumway.Compiler.Ast.Clause>>();
        foreach (var obj in objects)
        {
            if (obj.ClauseTerms.Count == 0) continue;
            var list = new List<Shumway.Compiler.Ast.Clause>(obj.ClauseTerms.Count);
            foreach (var enc in obj.ClauseTerms)
                list.Add(TermCodec.DecodeClause(enc));
            decoded[obj.ModuleName] = list;
        }
        if (decoded.Count == 0) return objects;

        // Per-module wrapper registries + the global public registry.
        var localReg = new Dictionary<string, Shumway.Compiler.Parsing.MetaWrapperUnfold.WrapperRegistry>();
        var publicReg = Shumway.Compiler.Parsing.MetaWrapperUnfold.WrapperRegistry.Empty;
        foreach (var obj in objects)
        {
            if (!decoded.TryGetValue(obj.ModuleName, out var cls)) continue;
            var reg = Shumway.Compiler.Parsing.MetaWrapperUnfold.DetectRegistry(cls);
            if (reg.Count == 0) continue;
            localReg[obj.ModuleName] = reg;
            var pubs = new HashSet<(string, int)>();
            foreach (var d in obj.Defined)
                if (d.Visibility == PredicateVisibility.Public)
                    pubs.Add((d.Indicator.Name, d.Indicator.Arity));
            var pub = reg.Restrict((n, a) => pubs.Contains((n, a)));
            if (pub.Count > 0)
            {
                publicReg = pub.MergeOver(publicReg);
                foreach (var (n, a) in pub.Keys)
                    publicWrappers.Add((obj.ModuleName, new PredicateRef(n, a)));
            }
        }
        if (publicReg.Count == 0) return objects;   // nothing visible cross-module

        var result = new List<ShmoObject>(objects.Count);
        foreach (var obj in objects)
        {
            // ADR-035 — a Debuggable object's WAM is the debug-shape code the debugger reads,
            // and its stop sites are keyed to the source the debugger opens. Rewriting its
            // call sites (meta-wrapper unfold) would reshape that WAM and desync the mapping,
            // so it is passed through untouched. (It still contributed its public wrappers to
            // the registry above, so release modules can still unfold against it.)
            if (obj.BuildMode == ShmoBuildMode.Debuggable)
            {
                result.Add(obj);
                continue;
            }
            if (!decoded.TryGetValue(obj.ModuleName, out var raw))
            {
                result.Add(obj);
                continue;
            }
            var own = localReg.TryGetValue(obj.ModuleName, out var lr)
                ? lr
                : Shumway.Compiler.Parsing.MetaWrapperUnfold.WrapperRegistry.Empty;
            // Shadowing follows call resolution: Any predicate this module
            // defines (template-shaped or not) takes its calls, so the public
            // wrapper registry must not apply to those indicators here — only
            // the module's own templates may (via `own`).
            var definedHere = new HashSet<(string, int)>();
            foreach (var d in obj.Defined)
                definedHere.Add((d.Indicator.Name, d.Indicator.Arity));
            var visiblePublics = publicReg.Restrict((n, a) => !definedHere.Contains((n, a)));
            var full = own.MergeOver(visiblePublics);
            // cross-contribution detection in one pass. `own` and
            // `visiblePublics` have disjoint domains (the latter excludes every
            // indicator this module defines), so "the cross-module registry
            // contributed" ⟺ the publics-only rewrite changes something. The
            // previous shape ran two full rewrites per module (a local-only
            // baseline + the merged pass) plus a per-clause diff — and its
            // "full changed where local didn't" test missed a clause carrying
            // both a local and a cross wrapper site (both passes changed it),
            // silently dropping that clause's cross unfold. This detection
            // catches it.
            var crossOnly = Shumway.Compiler.Parsing.MetaWrapperUnfold.Apply(raw, visiblePublics);
            if (ReferenceEquals(crossOnly, raw))
            {
                result.Add(obj);
                continue;
            }
            // Recompile input: the merged rewrite (local templates unfold too —
            // CompileFromParts would re-apply the local unfold anyway; doing it
            // here keeps the cascade behaviour identical to the previous code).
            var fullRewrite = Shumway.Compiler.Parsing.MetaWrapperUnfold.Apply(raw, full);

            // Compile again from the rewritten clauses.
            var rawAll = new List<Shumway.Compiler.Ast.Clause>(fullRewrite);
            AddSeeds(obj, rawAll);
            if (Recompile(obj, rawAll, obj.Imports, metas, out int errors) is not { } recompiled)
            {
                emit(LinkSeverity.Warning, "lto_unfold_recompile_failed",
                    $"module {obj.ModuleName}: cross-module unfold recompile failed "
                    + $"({errors} error(s)); keeping the original object.",
                    obj.ModuleName);
                result.Add(obj);
                continue;
            }
            emit(LinkSeverity.Info, "lto_unfold",
                $"module {obj.ModuleName}: cross-module meta-wrapper unfold applied; recompiled.",
                obj.ModuleName);
            result.Add(recompiled);
        }
        return result;
    }

    /// <summary>Stage 9 fid bridge: resolve the linker's <c>(module, PredicateRef)</c>
    /// seeds to the functor ids the compiled bytecode uses, against
    /// <paramref name="byName"/> (a <c>(functorName, arity) → fid</c> index built from
    /// the decoded predicates). A predicate's functor name is either mangled
    /// (<c>module$name</c>, for a local predicate — see <c>ModuleRewrite.MangledName</c>)
    /// or bare (<c>name</c>, for a public / dynamic predicate, and for a local entry that
    /// the linker promoted to public). We add both forms that exist: a seed's true fid is
    /// always one of them, and including the other (if it happens to name a different
    /// predicate) only over-KEEPS — sound, since the prune must never drop a seed. Pure;
    /// public for direct testing.</summary>
    public static HashSet<int> ResolveSeedFids(
        IEnumerable<(string Module, PredicateRef Pred)> seeds,
        IReadOnlyDictionary<(string Name, int Arity), int> byName)
    {
        var fids = new HashSet<int>();
        foreach (var (mod, pred) in seeds)
        {
            if (byName.TryGetValue((mod + "$" + pred.Name, pred.Arity), out int local))
                fids.Add(local);
            if (byName.TryGetValue((pred.Name, pred.Arity), out int bare))
                fids.Add(bare);
        }
        return fids;
    }

    /// <summary>Stage 10: append a human-readable WAM disassembly of every predicate in
    /// every bundle entry's final <c>CompiledBytecode</c> (the bytecode the bundle ships)
    /// to <paramref name="path"/>, with per-entry / per-predicate headers. Stripped
    /// predicates (their bodies dropped by <c>--strip-wam</c>) simply don't appear — so the
    /// dump is the ground truth of the Tier-0 code that remains.</summary>
    private static void DumpBundleWam(Bundle bundle, string path)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var entry in bundle.Entries)
        {
            byte[]? bc = entry.CompiledBytecode;
            if (bc is null || bc.Length == 0) continue;
            Shumway.Compiler.Wam.CompiledModule module;
            try { module = CompiledModuleCodec.Decode(bc); }
            catch (Exception ex)
            {
                sb.Append($";;; (module {entry.ModuleName}: WAM decode failed: {ex.Message})\n");
                continue;
            }
            sb.Append($";;; ===== WAM dump: module {entry.ModuleName} "
                + $"({module.Predicates.Count} predicates) =====\n");
            foreach (var p in module.Predicates)
            {
                var (atomId, arity) = FunctorTable.Lookup(p.FunctorId);
                string name = AtomTable.GetById(atomId)?.Name ?? "?";
                sb.Append($"\n;;; {name}/{arity} clauses={p.ClauseCount} bytes={p.Bytecode.Length}\n");
                foreach (var ins in Shumway.Core.Disassembler.Iterate(p.Bytecode, 0, p.Bytecode.Length))
                    sb.Append($"    {ins}\n");
            }
        }
        File.AppendAllText(path, sb.ToString());
    }

    /// <summary>Async wrapper. Offloads the synchronous
    /// <see cref="Link(LinkConfig)"/> onto the thread pool so a
    /// caller on a UI / hosting thread doesn't block. The link itself
    /// is CPU-bound; the wrapper is a courtesy, not a fundamentally
    /// async pipeline. Cancellation is honoured *before* the link
    /// starts (the inner pass runs to completion once dispatched).</summary>
    public static Task<LinkResult> LinkAsync(LinkConfig config,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<LinkResult>(cancellationToken);
        return Task.Run(() => Link(config), cancellationToken);
    }

    /// <summary>Convenience: reads each <paramref name="shmoPaths"/>
    /// from disk through <see cref="ShmoReader.ReadFromFile(string)"/>
    /// and runs the link. Useful for .NET callers that already have
    /// a directory of compiled objects from the
    /// <c>shumway-compile</c> CLI.</summary>
    public static LinkResult LinkFromFiles(
        IReadOnlyList<string> shmoPaths,
        IReadOnlyList<PredicateRef> entryPoints,
        bool allowUndefined = false,
        TextWriter? verboseOut = null,
        bool stripSource = false)
    {
        ArgumentNullException.ThrowIfNull(shmoPaths);
        ArgumentNullException.ThrowIfNull(entryPoints);
        var objects = new List<ShmoObject>(shmoPaths.Count);
        foreach (var p in shmoPaths)
            objects.Add(ShmoReader.ReadFromFile(p));
        return Link(new LinkConfig
        {
            Objects = objects,
            EntryPoints = entryPoints,
            AllowUndefined = allowUndefined,
            VerboseOut = verboseOut,
            StripSource = stripSource,
        });
    }

    /// <summary>Convenience: compiles each
    /// <paramref name="sources"/> in memory via
    /// <see cref="ShmoCompiler.CompileSource"/>, then runs the link.
    /// Tuple shape is <c>(moduleNameFallback, source)</c>: the actual
    /// module name still comes from a <c>:- module/1</c> directive if
    /// present, falling back to the supplied name otherwise. Useful
    /// for in-process callers that want to bundle a program without
    /// touching the filesystem.</summary>
    public static LinkResult LinkFromSources(
        IReadOnlyList<(string ModuleNameFallback, string Source)> sources,
        IReadOnlyList<PredicateRef> entryPoints,
        bool allowUndefined = false,
        TextWriter? verboseOut = null,
        bool stripSource = false)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(entryPoints);
        var objects = new List<ShmoObject>(sources.Count);
        foreach (var (name, src) in sources)
            objects.Add(ShmoCompiler.CompileSource(src, name));
        return Link(new LinkConfig
        {
            Objects = objects,
            EntryPoints = entryPoints,
            AllowUndefined = allowUndefined,
            VerboseOut = verboseOut,
            StripSource = stripSource,
        });
    }

    /// <summary>The multifile indicators of an object, recovered from its
    /// seed flags — so a linker recompile (which re-enters CompileFromParts
    /// from decoded clauses) re-marks them and the flag survives into the
    /// recompiled object's seeds. Defined visibility alone can't tell a
    /// multifile predicate from a plain dynamic one.</summary>
    private static HashSet<PredicateRef>? MultifileSeedSet(ShmoObject obj)
    {
        HashSet<PredicateRef>? set = null;
        foreach (var seed in obj.DynamicSeeds)
            if (seed.Multifile)
                (set ??= new HashSet<PredicateRef>()).Add(seed.Indicator);
        return set;
    }

    private static string? ResolveDefiningModule(PredicateRef p,
        Dictionary<PredicateRef, string> globalPublic,
        Dictionary<PredicateRef, List<string>> globalDynamic)
    {
        if (globalPublic.TryGetValue(p, out var mod)) return mod;
        if (globalDynamic.TryGetValue(p, out var dynList) && dynList.Count > 0)
            return dynList[0];
        return null;
    }

    /// <summary>entry-point resolution that doesn't require
    /// <c>:- public</c>. Falls back to scanning every module's local
    /// definitions when no public / dynamic match exists. Returns
    /// <c>null</c> + <paramref name="ambiguityMessage"/> = null for
    /// not-found, <c>null</c> + non-null message for the 2+ local
    /// matches case, or the resolved module name on success.</summary>
    private static string? ResolveEntryPointModule(PredicateRef p,
        Dictionary<PredicateRef, string> globalPublic,
        Dictionary<PredicateRef, List<string>> globalDynamic,
        Dictionary<string, Dictionary<PredicateRef, PredicateVisibility>> moduleDefined,
        out string? ambiguityMessage)
    {
        ambiguityMessage = null;
        if (globalPublic.TryGetValue(p, out var mod)) return mod;
        if (globalDynamic.TryGetValue(p, out var dynList) && dynList.Count > 0)
            return dynList[0];

        // No public/dynamic match — scan locals.
        List<string>? matches = null;
        foreach (var (modName, defs) in moduleDefined)
        {
            if (defs.ContainsKey(p))
            {
                matches ??= new List<string>();
                matches.Add(modName);
            }
        }
        if (matches is null || matches.Count == 0) return null;
        if (matches.Count == 1) return matches[0];
        matches.Sort(System.StringComparer.Ordinal);
        ambiguityMessage =
            $"Entry point {p} is defined as :- local in multiple modules ("
            + string.Join(", ", matches.Select(m => $"'{m}'"))
            + "). Mark exactly one definition :- public, or qualify the "
            + "entry as Module:Pred to disambiguate.";
        return null;
    }

    /// <summary>The objects with <see cref="LinkConfig.LoadGoal"/> after the
    /// initialization goals of the module it runs in: from there on the link
    /// checks it and reaches what it calls as it does any initialization goal.</summary>
    private static IReadOnlyList<ShmoObject> WithLoadGoal(LinkConfig config,
        Action<LinkSeverity, string, string, string?> emit, out Shumway.Compiler.Ast.Term? loadGoal)
    {
        loadGoal = null;
        var objects = config.Objects;
        if (!config.Library)
        {
            emit(LinkSeverity.Error, "load_goal_not_library",
                "A goal run when the bundle loads needs a library link.", null);
            return objects;
        }
        if (!ExecutableEmitter.TryReadGoal(config.LoadGoal!, out var goal, out string? error))
        {
            emit(LinkSeverity.Error, "load_goal_syntax", $"--goal: {error}", null);
            return objects;
        }
        int at = objects.Count - 1;
        if (config.LoadGoalModule is { } module)
        {
            at = -1;
            for (int i = 0; i < objects.Count; i++)
                if (objects[i].ModuleName == module) at = i;
        }
        if (at < 0)
        {
            emit(LinkSeverity.Error, "load_goal_module",
                $"--goal runs in module '{config.LoadGoalModule}', which no linked object is.", null);
            return objects;
        }
        var result = new List<ShmoObject>(objects);
        result[at] = result[at].WithInitializationGoal(goal);
        loadGoal = goal;
        return result;
    }

    /// <summary>Reflects every <c>--foreign-dll</c> assembly,
    /// returning the set of <c>[PrologPredicate]</c> <c>(name, arity)</c>
    /// indicators it exposes and (via <paramref name="assemblyNames"/>) the
    /// file names of the assemblies that carried at least one, for the bundle
    /// trailer. Pulled out of the main link body so the figures are computed
    /// once and available to both the library pull pre-pass (which must not
    /// pull a member to satisfy a foreign-provided reference) and the
    /// builtin-set snapshot.</summary>
    // Reached only for a link given --foreign-dll assemblies, which are loaded
    // from disk and are outside the trimmer's view by construction. A page
    // links when it rebuilds a bundle (ADR-076); a foreign assembly it cannot
    // load fails that link with a message.
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Only reached for the assemblies a link is given, loaded from disk.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "The types of an assembly loaded from disk, which trimming never removes.")]
    private static HashSet<PredicateRef> ReflectForeignAssemblies(
        LinkConfig config,
        Action<LinkSeverity, string, string, string?> emit,
        out List<string> assemblyNames)
    {
        var indicators = new HashSet<PredicateRef>();
        assemblyNames = new List<string>();
        foreach (var asmPath in config.ForeignAssemblies)
        {
            System.Reflection.Assembly asm;
            try { asm = System.Reflection.Assembly.LoadFrom(asmPath); }
            catch (Exception ex)
            {
                emit(LinkSeverity.Error, "foreign_assembly_load_failed",
                    $"Could not load foreign assembly '{asmPath}': {ex.Message}", null);
                continue;
            }
            int discovered = 0;
            foreach (var type in SafeGetTypes(asm))
            {
                foreach (var method in type.GetMethods(
                    System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Static
                    | System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    var attr = System.Reflection.CustomAttributeExtensions
                        .GetCustomAttribute<PrologPredicateAttribute>(method);
                    if (attr is null) continue;
                    string name = attr.Name ?? method.Name;
                    indicators.Add(new PredicateRef(name, attr.Arity));
                    discovered++;
                }
            }
            // Only record the assembly for runtime auto-load if we actually
            // found at least one [PrologPredicate] — avoids padding the trailer
            // (and the runtime probe path) with irrelevant DLLs.
            if (discovered > 0)
            {
                assemblyNames.Add(System.IO.Path.GetFileName(asmPath));
                emit(LinkSeverity.Info, "foreign_assembly_loaded",
                    $"Loaded foreign assembly '{System.IO.Path.GetFileName(asmPath)}' "
                    + $"with {discovered} [PrologPredicate] method(s).", null);
            }
            else
            {
                emit(LinkSeverity.Warning, "foreign_assembly_empty",
                    $"Foreign assembly '{asmPath}' carries no [PrologPredicate] "
                    + "methods; ignored.", null);
            }
        }
        return indicators;
    }

    /// <summary>C-archive library resolution (see
    /// <see cref="LinkConfig.Libraries"/>). The explicit objects are always
    /// linked; each library's members are pulled in only on demand to satisfy
    /// a reference the explicit set (plus builtins / prelude) leaves
    /// unresolved, searching libraries FIFO (first provider wins) and pulling
    /// transitively to a fixpoint. Returns the explicit objects followed by
    /// the pulled members in pull order; the caller runs the normal pipeline
    /// (LTO unfold + reachability + prune) over the whole set.
    ///
    /// <para>Pulls are at module granularity — like a C linker pulling a whole
    /// <c>.o</c> to get one symbol. This selection deliberately only needs to
    /// avoid UNDER-pulling: it follows the same call-graph / qref / ensure_linked
    /// edges the main reachability walk does, but on the pre-LTO graph. Any
    /// member it over-pulls the main walk drops as unreachable; anything it
    /// somehow under-pulls surfaces as a normal <c>missing_predicate</c>. The
    /// arity-meta / missing distinction is left entirely to the main
    /// walk — here an unresolved edge a library can't satisfy is just dropped.</para></summary>
    /// <summary>ADR-038 — resolve <c>use_module(library(X))</c> dependencies from
    /// the library search path: any dep the current input set does not already
    /// provide is compiled from <c>X.pl</c> (or read from <c>X.shmo</c>) under the
    /// search dirs and added, transitively. Convention: the library name is the
    /// module name. An unresolved dep is left for the reachability walk to report
    /// as a missing predicate.</summary>
    /// <summary>ADR-075, decision 5: what the dynamic libraries a link is
    /// made against offer, the library given first answering, and what the
    /// link used of each, for the record in the bundle.</summary>
    private sealed class DynlibRegistry
    {
        // A call by name: a public, and every predicate of a module without a
        // module directive, its compiler helpers aside (ADR-056, amendment).
        private readonly Dictionary<PredicateRef, string> _global = new();
        // A call to Module:p reaches any predicate the module defines (ADR-056).
        private readonly Dictionary<(string Module, PredicateRef Pred), string> _qualified = new();
        // An import from a module with module/2 reaches its exports.
        private readonly Dictionary<string, (string Library, HashSet<PredicateRef> Exports)> _exports =
            new(StringComparer.Ordinal);
        private readonly List<(string Name, HashSet<QualifiedPredicateRef> Uses)> _libraries = new();
        private readonly Dictionary<string, HashSet<QualifiedPredicateRef>> _usesOf = new(StringComparer.Ordinal);

        public readonly HashSet<string> Modules = new(StringComparer.Ordinal);
        public readonly Dictionary<string, IReadOnlyList<PredicateRef>> ExportsByModule = new(StringComparer.Ordinal);
        public readonly Dictionary<string, IReadOnlyList<ShmoImportEntry>> ImportsByModule = new(StringComparer.Ordinal);
        public readonly List<(string Module, bool Qualified, IReadOnlyList<ShmoDefinedPredicate> Defined,
            IReadOnlyList<Shumway.Compiler.Ast.Term> Templates)> MetaPredicates = new();

        public DynlibRegistry(IReadOnlyList<LinkDynamicLibrary> libraries)
        {
            foreach (var lib in libraries) Add(lib);
        }

        public bool Has(string name) => _usesOf.ContainsKey(name);

        /// <summary>A library after those already here: what it offers that an
        /// earlier one does not.</summary>
        public void Add(LinkDynamicLibrary lib)
        {
            if (!AddUnread(lib.Name)) return;
            foreach (var (module, qualified, defined, exports, imports, templates) in ModulesOf(lib.Library))
            {
                if (!Modules.Add(module)) continue;
                if (templates.Count > 0) MetaPredicates.Add((module, qualified, defined, templates));
                if (qualified)
                {
                    _exports[module] = (lib.Name, new HashSet<PredicateRef>(exports));
                    // One every module sees is not imported from it.
                    var own = new HashSet<PredicateRef>();
                    foreach (var d in defined) own.Add(d.Indicator);
                    foreach (var i in imports) own.Add(i.Pred);
                    var offered = new List<PredicateRef>(exports.Count);
                    foreach (var p in exports)
                        if (own.Contains(p) || !IsSystemPredicate(p)) offered.Add(p);
                    ExportsByModule[module] = offered;
                    ImportsByModule[module] = imports;
                }
                foreach (var d in defined)
                {
                    _qualified.TryAdd((module, d.Indicator), lib.Name);
                    if (d.Visibility == PredicateVisibility.Public
                        || (!qualified && !IsCompilerHelper(d.Indicator)))
                        _global.TryAdd(d.Indicator, lib.Name);
                }
            }
        }

        /// <summary>A library recorded with nothing it offers: the bundle
        /// attaches it, and uses none of it. False when it is here.</summary>
        public bool AddUnread(string name)
        {
            if (_usesOf.ContainsKey(name)) return false;
            var uses = new HashSet<QualifiedPredicateRef>();
            _libraries.Add((name, uses));
            _usesOf[name] = uses;
            return true;
        }

        private static IEnumerable<(string Module, bool Qualified, IReadOnlyList<ShmoDefinedPredicate> Defined,
            IReadOnlyList<PredicateRef> Exports, IReadOnlyList<ShmoImportEntry> Imports,
            IReadOnlyList<Shumway.Compiler.Ast.Term> Templates)> ModulesOf(Bundle library)
        {
            foreach (var e in library.Entries)
                if (e.ModuleName != Prelude.ModuleName)
                    yield return (e.ModuleName, e.IsExportQualified, e.Defined, e.Exports, e.Imports, e.MetaPredicates);
            var members = new List<ShmoObject>(library.ArchiveMembers.Count);
            var exports = new Dictionary<string, IReadOnlyList<PredicateRef>>(StringComparer.Ordinal);
            foreach (var member in library.ArchiveMembers)
            {
                var o = ShmoReader.FromBytes(member.ShmoBytes);
                members.Add(o);
                if (o.IsExportQualified) exports[o.ModuleName] = o.Exports;
            }
            foreach (var o in members)
            {
                // Nothing linked it: what it imports whole is still a name.
                var imports = new List<ShmoImportEntry>(o.Imports);
                foreach (var d in o.LibraryDeps)
                    if (d.Filter is null && exports.TryGetValue(d.LibName, out var offered))
                        foreach (var p in offered) imports.Add(new ShmoImportEntry(p, d.LibName));
                yield return (o.ModuleName, o.IsExportQualified, o.Defined, o.Exports, imports, o.MetaPredicates);
            }
        }

        private static bool IsCompilerHelper(PredicateRef p)
            => PrologEngine.IsMetaHelperFunctorName(Shumway.Core.FunctorTable.Intern(
                Shumway.Core.AtomTable.Intern(p.Name, permanent: true).Id, p.Arity));

        private bool Use(string library, string module, PredicateRef p)
        {
            _usesOf[library].Add(new QualifiedPredicateRef(module, p.Name, p.Arity));
            return true;
        }

        public bool OffersGlobal(PredicateRef p) => _global.ContainsKey(p);

        public bool TryGlobal(PredicateRef p)
            => _global.TryGetValue(p, out var lib) && Use(lib, "", p);

        public bool TryQualified(string module, PredicateRef p)
            => _qualified.TryGetValue((module, p), out var lib) && Use(lib, module, p);

        public bool TryImport(string module, PredicateRef p)
            => _exports.TryGetValue(module, out var e) && e.Exports.Contains(p) && Use(e.Library, module, p);

        /// <summary>Each library with what was used of it, in a stable order.</summary>
        public IReadOnlyList<BundleDynamicLibrary> Record()
        {
            var record = new List<BundleDynamicLibrary>(_libraries.Count);
            foreach (var (name, uses) in _libraries)
            {
                var sorted = new List<QualifiedPredicateRef>(uses);
                sorted.Sort((a, b) =>
                {
                    int c = string.CompareOrdinal(a.Module, b.Module);
                    if (c == 0) c = string.CompareOrdinal(a.Name, b.Name);
                    return c != 0 ? c : a.Arity.CompareTo(b.Arity);
                });
                record.Add(new BundleDynamicLibrary(name, sorted));
            }
            return record;
        }
    }

    /// <summary>ADR-075: a library offers each name from one module. A
    /// predicate of a module without a module directive is reached by its name
    /// once the library is attached, so two such modules that define it, or one
    /// that defines it static and one dynamic, fail the link. Dynamic ones in
    /// both are one predicate with the clauses of both.</summary>
    private static void RefuseSharedLibraryNames(IReadOnlyList<ShmoObject> objects,
        Action<LinkSeverity, string, string, string?> emit)
    {
        var offered = new Dictionary<PredicateRef, (string Module, bool Dynamic)>();
        foreach (var obj in objects)
        {
            if (obj.IsExportQualified) continue;
            foreach (var d in obj.Defined)
            {
                int fid = Shumway.Core.FunctorTable.Intern(
                    Shumway.Core.AtomTable.Intern(d.Indicator.Name, permanent: true).Id, d.Indicator.Arity);
                if (PrologEngine.IsGlobalHookFunctor(fid) || PrologEngine.IsMetaHelperFunctorName(fid)) continue;
                bool dynamic = d.Visibility == PredicateVisibility.Dynamic;
                if (!offered.TryGetValue(d.Indicator, out var other))
                {
                    offered[d.Indicator] = (obj.ModuleName, dynamic);
                    continue;
                }
                if (other.Module == obj.ModuleName || (dynamic && other.Dynamic)) continue;
                emit(LinkSeverity.Error, "shared_library_name",
                    $"{d.Indicator} is defined by both '{other.Module}' and '{obj.ModuleName}': "
                    + "a library offers each name from one module.", obj.ModuleName);
            }
        }
    }

    private static IReadOnlyList<ShmoObject> PullLibraryDirDeps(
        IReadOnlyList<ShmoObject> input,
        IReadOnlyList<string> libraryDirs,
        IEnumerable<string> provided,
        Action<LinkSeverity, string, string, string?> emit)
    {
        var result = new List<ShmoObject>(input);
        var have = new HashSet<string>(result.Select(o => o.ModuleName));
        have.UnionWith(provided);
        var queue = new Queue<ShmoObject>(result);
        while (queue.Count > 0)
        {
            var obj = queue.Dequeue();
            foreach (var dep in obj.LibraryDeps)
            {
                if (dep.Baked || have.Contains(dep.LibName)) continue;
                string? path = ResolveLibraryFile(dep.LibName, libraryDirs);
                if (path is null) continue;   // reachability walk reports the gap
                ShmoObject? pulled = null;
                try
                {
                    if (path.EndsWith(".shmo", StringComparison.OrdinalIgnoreCase))
                        pulled = ShmoReader.FromBytes(System.IO.File.ReadAllBytes(path));
                    else
                        pulled = ShmoCompiler.CompileSource(
                            Shumway.Core.TextFile.ReadAllText(path), dep.LibName,
                            libraryDirs: libraryDirs);
                }
                catch (Exception ex)
                {
                    emit(LinkSeverity.Error, "library_pull_failed",
                        $"library '{dep.LibName}' ({path}): {ex.Message}", dep.LibName);
                    continue;
                }
                if (pulled is not null && have.Add(pulled.ModuleName))
                {
                    result.Add(pulled);
                    queue.Enqueue(pulled);
                    emit(LinkSeverity.Info, "library_pulled",
                        $"pulled library '{pulled.ModuleName}' from {path}.", null);
                }
            }
        }
        return result;
    }

    /// <summary>ADR-038 §4: a dependency nothing else provided, on a library the
    /// engine serves from a dialect shim (no file on the search path), links the
    /// shim's source, transitively. A shim with no code is provided as it stands
    /// and named in <paramref name="withoutCode"/>.</summary>
    private static IReadOnlyList<ShmoObject> PullShimDeps(
        IReadOnlyList<ShmoObject> input,
        HashSet<string> archived,
        out HashSet<string> withoutCode,
        Action<LinkSeverity, string, string, string?> emit)
    {
        withoutCode = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ShmoObject>(input);
        var have = new HashSet<string>(result.Select(o => o.ModuleName));
        have.UnionWith(archived);
        var queue = new Queue<ShmoObject>(result);
        while (queue.Count > 0)
        {
            var obj = queue.Dequeue();
            foreach (var dep in obj.LibraryDeps)
            {
                if (dep.Baked || have.Contains(dep.LibName) || withoutCode.Contains(dep.LibName)
                    || !DialectRegistry.TryResolve(obj.Dialect, dep.LibName,
                           out string source, out _, out _))
                    continue;
                if (source.Length == 0)
                {
                    withoutCode.Add(dep.LibName);
                    continue;
                }
                ShmoObject pulled;
                try
                {
                    pulled = ShmoCompiler.CompileSource(source, dep.LibName);
                }
                catch (Exception ex)
                {
                    emit(LinkSeverity.Error, "library_pull_failed",
                        $"library '{dep.LibName}' (the engine's own): {ex.Message}", dep.LibName);
                    continue;
                }
                if (have.Add(pulled.ModuleName))
                {
                    result.Add(pulled);
                    queue.Enqueue(pulled);
                    emit(LinkSeverity.Info, "library_pulled",
                        $"linked the engine's library '{dep.LibName}'.", null);
                }
            }
        }
        return result;
    }

    /// <summary>ADR-038 — resolve one-arg <c>use_module(library(X))</c> import-all
    /// dependencies. The compiler records the dep but does not touch the library;
    /// here the linker has X's export surface, so for each module with such a dep
    /// it builds the full import table (its existing two-arg imports ∪ every export
    /// of each import-all library) and recompiles it from its clause terms so the
    /// bare imported calls mangle to <c>Source$pred</c>. A predicate the
    /// library re-exports is imported from the module that defines it, as a
    /// consult imports it.</summary>
    internal static IReadOnlyList<ShmoObject> ResolveImportAllDeps(
        IReadOnlyList<ShmoObject> input,
        IReadOnlyDictionary<string, IReadOnlyList<PredicateRef>> libraryExports,
        IReadOnlyDictionary<string, IReadOnlyList<ShmoImportEntry>> libraryImports,
        LinkMetaTemplates metas,
        Action<LinkSeverity, string, string, string?> emit)
    {
        foreach (var o in input)
        {
            metas.Add(o);
            metas.AddUsers(o);
            foreach (var d in o.Defined)
                if (d.Visibility == PredicateVisibility.Public) metas.AddVisible(new[] { d.Indicator });
        }
        foreach (var o in input)
            foreach (var d in o.LibraryDeps)
                if (d.Baked && LibraryBundles.IsEngineLibrary(d.LibName))
                    foreach (var e in LibraryBundles.Get(d.LibName).Entries)
                        metas.Add(e.ModuleName, e.IsExportQualified, e.Defined, e.MetaPredicates);
        var exportsByModule = new Dictionary<string, IReadOnlyList<PredicateRef>>();
        foreach (var o in input)
            if (o.IsExportQualified)
                exportsByModule[o.ModuleName] = o.Exports;
        // A module of a dynamic library linked against (ADR-075).
        foreach (var (module, exports) in libraryExports)
            exportsByModule.TryAdd(module, exports);
        // An engine library that is an export-qualified module (ADR-038, second
        // amendment) has its surface in its baked bundle; a legacy one offers
        // bare publics and nothing to import.
        foreach (var o in input)
            foreach (var d in o.LibraryDeps)
                if (d.Baked && !exportsByModule.ContainsKey(d.LibName)
                    && BakedExportsOf(d.LibName) is { } baked)
                    exportsByModule[d.LibName] = baked;

        // What each module defines, and where it imports the rest from.
        var surfaces = new Dictionary<string, (HashSet<PredicateRef>? Defined, Dictionary<PredicateRef, string> From)>(
            StringComparer.Ordinal);
        var byName = new Dictionary<string, ShmoObject>(StringComparer.Ordinal);
        foreach (var o in input) byName.TryAdd(o.ModuleName, o);
        (HashSet<PredicateRef>? Defined, Dictionary<PredicateRef, string> From) SurfaceOf(string module)
        {
            if (surfaces.TryGetValue(module, out var known)) return known;
            var from = new Dictionary<PredicateRef, string>();
            HashSet<PredicateRef>? defined = null;
            if (byName.TryGetValue(module, out var o))
            {
                defined = new HashSet<PredicateRef>();
                foreach (var d in o.Defined) defined.Add(d.Indicator);
                foreach (var i in o.Imports) from.TryAdd(i.Pred, i.Source);
                foreach (var d in o.LibraryDeps)
                    if (d.Filter is null && exportsByModule.TryGetValue(d.LibName, out var offered))
                        foreach (var p in offered) from.TryAdd(p, d.LibName);
            }
            else if (libraryImports.TryGetValue(module, out var imports))
                foreach (var i in imports) from.TryAdd(i.Pred, i.Source);
            return surfaces[module] = (defined, from);
        }
        // The module that defines what `source` exports; null for a predicate
        // every module sees, which is not imported.
        string? ProviderOf(string source, PredicateRef p)
        {
            string cur = source;
            for (var seen = new HashSet<string>(StringComparer.Ordinal); seen.Add(cur);)
            {
                var (defined, from) = SurfaceOf(cur);
                if (defined is not null && defined.Contains(p)) return cur;
                if (!from.TryGetValue(p, out string? next))
                    return defined is not null && IsSystemPredicate(p) ? null : cur;
                cur = next;
            }
            return source;
        }

        var result = new List<ShmoObject>(input.Count);
        foreach (var obj in input)
        {
            bool hasImportAll = false;
            foreach (var d in obj.LibraryDeps)
                if (d.Filter is null && (!d.Baked || exportsByModule.ContainsKey(d.LibName)))
                { hasImportAll = true; break; }
            if (obj.ClauseTerms.Count == 0) { result.Add(obj); continue; }

            var imports = new List<ShmoImportEntry>(obj.Imports.Count);
            var seen = new HashSet<PredicateRef>();
            bool gained = false;
            void Import(PredicateRef p, string from)
            {
                string? provider = ProviderOf(from, p);
                if (provider == obj.ModuleName) provider = null;   // its own, back through a re-export
                if (provider is not null) imports.Add(new ShmoImportEntry(p, provider));
            }
            foreach (var e in obj.Imports)
            {
                seen.Add(e.Pred);
                int had = imports.Count;
                Import(e.Pred, e.Source);
                gained |= imports.Count == had || imports[had].Source != e.Source;
            }
            foreach (var dep in obj.LibraryDeps)
            {
                if (!hasImportAll || dep.Filter is not null) continue;
                if (!exportsByModule.TryGetValue(dep.LibName, out var exports))
                    continue;   // unresolved library — reported by the check above
                foreach (var p in exports)
                    if (seen.Add(p)) { Import(p, dep.LibName); gained = true; }
            }
            if (!gained && !metas.CallsUsers(obj) && (obj.KnewItsCallees
                || (!metas.HasOwnUnknown(obj, imports)
                    && !metas.CalledFrom(obj.ModuleName, imports, () => ClausesOf(obj)))))
            {
                result.Add(obj);
                continue;
            }
            var recompiled = Recompile(obj, ClausesOf(obj), imports, metas, out int errors);
            if (recompiled is null)
                emit(LinkSeverity.Warning, "import_resolve_recompile_failed",
                    $"module {obj.ModuleName}: import-resolution recompile failed "
                    + $"({errors} error(s)); keeping the original object.",
                    obj.ModuleName);
            result.Add(recompiled ?? obj);
        }
        return result;
    }

    /// <summary>ADR-040 (Arity amendment): a name the program defines
    /// public or dynamic is the program's in every module. A module compiled
    /// under arity_compat imported library(arity_compat)'s predicate of that
    /// name without seeing the other modules: the import is taken out and
    /// the module compiled again.</summary>
    private static IReadOnlyList<ShmoObject> KeepProgramNamesFromArityLibrary(
        IReadOnlyList<ShmoObject> input, LinkMetaTemplates metas,
        Action<LinkSeverity, string, string, string?> emit)
    {
        bool anyImport = false;
        foreach (var o in input)
        {
            foreach (var e in o.Imports)
                if (e.Source == LibraryBundles.Arity) { anyImport = true; break; }
            if (anyImport) break;
        }
        if (!anyImport) return input;
        var definedIn = new Dictionary<PredicateRef, string>();
        foreach (var o in input)
            foreach (var d in o.Defined)
                if (d.Visibility is PredicateVisibility.Public or PredicateVisibility.Dynamic)
                    definedIn.TryAdd(d.Indicator, o.ModuleName);

        var result = new List<ShmoObject>(input.Count);
        var noted = new HashSet<PredicateRef>();
        bool changed = false;
        foreach (var obj in input)
        {
            List<ShmoImportEntry>? kept = null;
            for (int i = 0; i < obj.Imports.Count; i++)
            {
                ShmoImportEntry entry = obj.Imports[i];
                if (entry.Source == LibraryBundles.Arity
                    && definedIn.TryGetValue(entry.Pred, out string? owner))
                {
                    if (kept is null)
                    {
                        kept = new List<ShmoImportEntry>(obj.Imports.Count);
                        for (int j = 0; j < i; j++) kept.Add(obj.Imports[j]);
                    }
                    if (noted.Add(entry.Pred))
                        emit(LinkSeverity.Info, "program_keeps_library_name",
                            $"{entry.Pred}: the program runs the definition in module '{owner}', "
                            + "not the one of library(arity_compat).", owner);
                }
                else kept?.Add(entry);
            }
            if (kept is null) { result.Add(obj); continue; }
            if (obj.ClauseTerms.Count == 0)
            {
                emit(LinkSeverity.Warning, "library_name_kept_by_module",
                    $"module {obj.ModuleName} was compiled without its clause terms and cannot be "
                    + "compiled again: its calls to names the program defines and "
                    + "library(arity_compat) exports run the library's.", obj.ModuleName);
                result.Add(obj);
                continue;
            }
            var recompiled = Recompile(obj, ClausesOf(obj), kept, metas, out int errors);
            if (recompiled is null)
                emit(LinkSeverity.Warning, "import_resolve_recompile_failed",
                    $"module {obj.ModuleName}: import-resolution recompile failed "
                    + $"({errors} error(s)); keeping the original object.", obj.ModuleName);
            result.Add(recompiled ?? obj);
            changed = true;
        }
        return changed ? result : input;
    }

    /// <summary>What a native library exports for the blocks of the reached
    /// predicates: the C functions they call, and the <c>extern</c> char arrays
    /// and char pointers they name, as <c>name DATA</c> (ADR-022). Sorted.</summary>
    internal static List<string> NativeExportsOf(
        IReadOnlyList<ShmoObject> objects, HashSet<(string, PredicateRef)> reached)
    {
        // The :- c declarations of the whole program: a typedef or an extern
        // can come from another module's region.
        var decls = new List<Shumway.Compiler.NativeC.CDecl>();
        foreach (var obj in objects)
            if (!string.IsNullOrEmpty(obj.NativeDecls))
                decls.AddRange(Shumway.Compiler.NativeC.CParser.ParseDeclarations(obj.NativeDecls!));
        var typedefs = new Dictionary<string, Shumway.Compiler.NativeC.CType>();
        var externText = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in decls)
            if (d is Shumway.Compiler.NativeC.CTypedef td) typedefs[td.Alias] = td.Underlying;
        // A global a module of the program defines is the program's.
        var defined = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in decls)
            if (d is Shumway.Compiler.NativeC.CGlobalVar { IsExtern: false } own) defined.Add(own.Name);
        foreach (var d in decls)
            if (d is Shumway.Compiler.NativeC.CGlobalVar { IsExtern: true } g && !defined.Contains(g.Name))
            {
                var t = Shumway.Compiler.NativeC.NativeBlockTyping.ResolveTypedef(g.Type, typedefs);
                if (Shumway.Compiler.NativeC.CScalars.IsCharacter(t.Name)
                    && (g.IsArray ? t.PointerDepth == 0 : t.PointerDepth == 1))
                    externText.Add(g.Name);
            }

        var functions = new SortedSet<string>(StringComparer.Ordinal);
        var data = new SortedSet<string>(StringComparer.Ordinal);
        var pending = new Stack<Shumway.Compiler.Ast.Term>();
        foreach (var obj in objects)
        {
            if (obj.NativeBlocks.Count == 0) continue;
            var blocks = new Dictionary<string, ShmoNativeBlock>(StringComparer.Ordinal);
            foreach (var b in obj.NativeBlocks) blocks[b.Name] = b;
            var used = new HashSet<string>(StringComparer.Ordinal);
            var encoded = new List<byte[]>(obj.ClauseTerms);
            foreach (var seed in obj.DynamicSeeds) encoded.AddRange(seed.EncodedClauses);
            foreach (var enc in encoded)
            {
                Shumway.Compiler.Ast.Term clause = TermCodec.DecodeClause(enc).Term;
                Shumway.Compiler.Ast.Term head = clause is Shumway.Compiler.Ast.CompoundTerm { Functor: ":-", Args.Length: 2 } rule ? rule.Args[0] : clause;
                var indicator = head switch
                {
                    Shumway.Compiler.Ast.AtomTerm a => new PredicateRef(a.Name, 0),
                    Shumway.Compiler.Ast.CompoundTerm c => new PredicateRef(c.Functor, c.Args.Length),
                    _ => default,
                };
                if (indicator.Name is null || !reached.Contains((obj.ModuleName, indicator))) continue;
                pending.Clear();
                pending.Push(clause);
                while (pending.Count > 0)
                {
                    if (pending.Pop() is not Shumway.Compiler.Ast.CompoundTerm t) continue;
                    if (t.Functor == "$native_run" && t.Args.Length >= 1 && t.Args[0] is Shumway.Compiler.Ast.AtomTerm block)
                        used.Add(block.Name);
                    foreach (var arg in t.Args) pending.Push(arg);
                }
            }
            foreach (string name in used)
            {
                if (!blocks.TryGetValue(name, out var block)) continue;
                var calls = new HashSet<string>(StringComparer.Ordinal);
                var names = new HashSet<string>(StringComparer.Ordinal);
                NativeTransform.CollectNames(Shumway.Compiler.NativeC.CParser.ParseStatements(block.RawText), calls, names);
                foreach (string f in calls) functions.Add(f);
                foreach (string n in names)
                    if (externText.Contains(n)) data.Add(n + " DATA");
            }
        }
        var result = new List<string>(functions.Count + data.Count);
        result.AddRange(functions);
        result.AddRange(data);
        return result;
    }

    internal static bool IsSystemPredicate(PredicateRef p)
    {
        int fid = Shumway.Core.FunctorTable.Intern(Shumway.Core.AtomTable.Intern(p.Name, permanent: true).Id, p.Arity);
        if (Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _)) return true;
        return ShmoCompiler.PreludePublics.Value.Contains(p);
    }

    /// <summary>The exports of an engine library baked as an export-qualified
    /// module, or null for a legacy one and for a name that is no engine
    /// library.</summary>
    private static IReadOnlyList<PredicateRef>? BakedExportsOf(string libName)
    {
        if (!LibraryBundles.IsEngineLibrary(libName)) return null;
        foreach (var entry in LibraryBundles.Get(libName).Entries)
            if (entry.IsExportQualified && entry.ModuleName == libName)
                return entry.Exports;
        return null;
    }

    // A literal head an assertz/1, asserta/1 or assert/1 names, keyed as the
    // assert keys it when it runs (ADR-038, sixth amendment).
    private static HashSet<(string Module, int Fid)> AssertedPredicates(IReadOnlyList<ShmoObject> objects,
        IReadOnlyDictionary<string, ShmoObject> byModule,
        IReadOnlyDictionary<string, Dictionary<PredicateRef, string>> imports)
    {
        var result = new HashSet<(string, int)>();
        foreach (var obj in objects)
        {
            // Without it, an assert of an undeclared predicate is an error.
            bool refused = false;
            foreach (var f in obj.Flags)
                if (f.Flag == "implicit_dynamic") refused = f.Value != "true";
            if (refused) continue;
            var heads = new HashSet<(string? Module, int Fid)>();
            foreach (var clause in ClausesOf(obj))
                if (clause.Kind == Shumway.Compiler.Ast.ClauseKind.Rule)
                    PrologEngine.ScanForAssertHeads(
                        ((Shumway.Compiler.Ast.CompoundTerm)clause.Term).Args[1], heads);
            var from = new Dictionary<int, string>();
            if (imports.TryGetValue(obj.ModuleName, out var theirs))
                foreach (var (p, source) in theirs) from[LinkMetaTemplates.Fid(p)] = source;
            foreach (var (named, fid) in heads)
            {
                string module = named ?? (from.TryGetValue(fid, out string? source) ? source : obj.ModuleName);
                bool owns = byModule.TryGetValue(module, out var o)
                    ? o.IsExportQualified && !o.ArityCompat
                    : module != PrologEngine.DefaultModuleName;
                result.Add((owns ? module : "", fid));
            }
        }
        return result;
    }

    // The raw clauses of a module, static and dynamic.
    private static List<Shumway.Compiler.Ast.Clause> ClausesOf(ShmoObject obj)
    {
        var clauses = new List<Shumway.Compiler.Ast.Clause>(obj.ClauseTerms.Count);
        foreach (var enc in obj.ClauseTerms) clauses.Add(TermCodec.DecodeClause(enc));
        AddSeeds(obj, clauses);
        return clauses;
    }

    private static void AddSeeds(ShmoObject obj, List<Shumway.Compiler.Ast.Clause> clauses)
    {
        foreach (var seed in obj.DynamicSeeds)
            foreach (var enc in seed.EncodedClauses)
                clauses.Add(TermCodec.DecodeClause(enc));
    }

    /// <summary>A module compiled again from its clauses, all of them, with
    /// the import table and the meta-predicate declarations the link has. The
    /// rest of the object stays as it was: its dialect, operators, flags,
    /// native blocks. Null when it does not compile.</summary>
    private static ShmoObject? Recompile(ShmoObject obj, List<Shumway.Compiler.Ast.Clause> clauses,
        IReadOnlyList<ShmoImportEntry> imports, LinkMetaTemplates metas, out int errorCount,
        IReadOnlyCollection<PredicateRef>? promoted = null, ShmoBuildMode? mode = null)
    {
        var publicSet = new HashSet<PredicateRef>();
        var dynamicSet = new HashSet<PredicateRef>();
        foreach (var d in obj.Defined)
        {
            if (d.Visibility == PredicateVisibility.Public) publicSet.Add(d.Indicator);
            else if (d.Visibility == PredicateVisibility.Dynamic) dynamicSet.Add(d.Indicator);
        }
        if (promoted is not null) publicSet.UnionWith(promoted);
        var errors = new List<ShmoCompileError>();
        var res = ShmoCompiler.CompileFromParts(
            obj.ModuleName, obj.Source, clauses, publicSet, dynamicSet,
            new List<PredicateRef>(obj.EnsureLinked),
            new List<QualifiedPredicateRef>(), mode ?? obj.BuildMode, errors,
            keepSource: !string.IsNullOrEmpty(obj.Source),
            arityCompat: obj.ArityCompat,
            nativeDecls: obj.NativeDecls,
            nativeSet: NativeSet(obj),
            compiledNativeBlocks: obj.NativeBlocks,
            operatorDefs: obj.Operators,
            flagSettings: obj.Flags,
            initializationGoals: obj.InitializationGoals,
            multifileSet: MultifileSeedSet(obj),
            isExportQualified: obj.IsExportQualified,
            exports: obj.Exports,
            imports: imports,
            libraryDeps: obj.LibraryDeps,
            dynamicLibraries: obj.DynamicLibraries,
            dialect: obj.Dialect,
            metaArgSpec: metas.SpecOf(obj.ModuleName, imports),
            metaPredicates: obj.MetaPredicates,
            isVisibleGlobal: metas.IsVisibleGlobal,
            qualifiedResolver: metas.ResolveUser,
            knewItsCallees: obj.KnewItsCallees);
        errorCount = errors.Count;
        return res.Success ? res.Object : null;
    }

    private static string? ResolveLibraryFile(string libName, IReadOnlyList<string> dirs)
    {
        foreach (string dir in dirs)
            foreach (string ext in new[] { ".shmo", ".pl" })
            {
                string cand = System.IO.Path.Combine(dir, libName + ext);
                try { if (System.IO.File.Exists(cand)) return cand; }
                catch { /* an invalid path component — skip */ }
            }
        return null;
    }

    private static IReadOnlyList<ShmoObject> PullLibraryMembers(
        IReadOnlyList<ShmoObject> explicitObjects,
        IReadOnlyList<LinkLibrary> libraries,
        IReadOnlyList<PredicateRef> entryPoints,
        ISet<PredicateRef> foreignIndicators,
        Action<LinkSeverity, string, string, string?> emit)
    {
        // FIFO-ordered flat list of every library member.
        var libMembers = new List<(string Lib, ShmoObject Member)>();
        foreach (var lib in libraries)
            foreach (var m in lib.Members)
                libMembers.Add((lib.Name, m));

        // Namespace over the currently-included modules; grows as members pull.
        var included = new Dictionary<string, ShmoObject>();
        var publicOf = new Dictionary<PredicateRef, string>();
        var dynamicOf = new Dictionary<PredicateRef, List<string>>();
        var definedOf = new Dictionary<string, HashSet<PredicateRef>>();

        void Index(ShmoObject o)
        {
            if (!definedOf.TryGetValue(o.ModuleName, out var defs))
                definedOf[o.ModuleName] = defs = new HashSet<PredicateRef>();
            foreach (var d in o.Defined)
            {
                defs.Add(d.Indicator);
                // TryAdd keeps the first: explicit objects (indexed up front)
                // win over libraries, and earlier libraries win over later —
                // the FIFO / "explicit wins" tie-break, for free.
                if (d.Visibility == PredicateVisibility.Public)
                    publicOf.TryAdd(d.Indicator, o.ModuleName);
                else if (d.Visibility == PredicateVisibility.Dynamic)
                {
                    if (!dynamicOf.TryGetValue(d.Indicator, out var list))
                        dynamicOf[d.Indicator] = list = new List<string>();
                    list.Add(o.ModuleName);
                }
            }
        }

        foreach (var o in explicitObjects)
            if (included.TryAdd(o.ModuleName, o)) Index(o); // dup module: main link diagnoses

        // Builtins + prelude publics never trigger a pull.
        StandardBuiltins.EnsureRegistered();
        MetaBuiltins.EnsureRegistered();
        var available = new HashSet<PredicateRef>();
        foreach (var b in BuiltinsRegistry.AllEntries())
            available.Add(new PredicateRef(b.Name, b.Arity));
        available.Add(new PredicateRef("true", 0));
        available.Add(new PredicateRef("fail", 0));
        available.Add(new PredicateRef("false", 0));
        foreach (var d in PreludeObject.Defined)
            if (d.Visibility == PredicateVisibility.Public)
                available.Add(d.Indicator);
        // Foreign predicates (from --foreign-dll) resolve too — never pull a
        // library member to satisfy one.
        available.UnionWith(foreignIndicators);

        var pulled = new List<ShmoObject>();
        var queue = new Queue<(string Module, PredicateRef Pred)>();
        var reached = new HashSet<(string, PredicateRef)>();
        var entered = new HashSet<string>();

        // Pull the first FIFO library member that provides `pred`. For call
        // edges only a cross-module-visible (:- public / :- dynamic) definition
        // qualifies; for entry / ensure_linked roots a local definition counts
        // too (entry-point local promotion). A module name already taken (by an
        // explicit object or an earlier pull) is skipped — first module wins.
        bool PullProviding(PredicateRef pred, bool crossModuleOnly)
        {
            foreach (var (libName, m) in libMembers)
            {
                if (included.ContainsKey(m.ModuleName)) continue;
                bool provides = false;
                foreach (var d in m.Defined)
                    if (d.Indicator.Equals(pred)
                        && (!crossModuleOnly || d.Visibility != PredicateVisibility.Local))
                    { provides = true; break; }
                if (!provides) continue;
                included[m.ModuleName] = m;
                Index(m);
                pulled.Add(m);
                emit(LinkSeverity.Info, "library_member_pulled",
                    $"pulled module '{m.ModuleName}' from library '{libName}' to satisfy {pred}.",
                    m.ModuleName);
                return true;
            }
            return false;
        }

        // Pull a member by module name (an explicit Module:Pred qualified ref).
        bool PullModule(string moduleName)
        {
            if (included.ContainsKey(moduleName)) return true;
            foreach (var (libName, m) in libMembers)
            {
                if (m.ModuleName != moduleName) continue;
                included[m.ModuleName] = m;
                Index(m);
                pulled.Add(m);
                emit(LinkSeverity.Info, "library_member_pulled",
                    $"pulled module '{m.ModuleName}' from library '{libName}' (qualified reference).",
                    m.ModuleName);
                return true;
            }
            return false;
        }

        // Enqueue the provider(s) of a call-edge target, pulling a library
        // member first when the included set can't satisfy it.
        void ResolveEdge(string curMod, PredicateRef target)
        {
            if (definedOf.TryGetValue(curMod, out var dm) && dm.Contains(target))
            { queue.Enqueue((curMod, target)); return; }
            if (publicOf.TryGetValue(target, out var pmod))
            { queue.Enqueue((pmod, target)); return; }
            if (dynamicOf.TryGetValue(target, out var dmods))
            { foreach (var d in dmods) queue.Enqueue((d, target)); return; }
            if (available.Contains(target)) return;
            if (PullProviding(target, crossModuleOnly: true))
            {
                if (publicOf.TryGetValue(target, out var pmod2)) queue.Enqueue((pmod2, target));
                else if (dynamicOf.TryGetValue(target, out var dmods2))
                    foreach (var d in dmods2) queue.Enqueue((d, target));
            }
            // else leave unresolved — the main walk reports missing / arity-meta.
        }

        // Roots: entry points (which may live only in a library).
        foreach (var ep in entryPoints)
        {
            if (publicOf.TryGetValue(ep, out var pmod)) { queue.Enqueue((pmod, ep)); continue; }
            if (dynamicOf.TryGetValue(ep, out var dmods))
            { foreach (var d in dmods) queue.Enqueue((d, ep)); continue; }
            string? localMod = FindDefiningModule(definedOf, ep);
            if (localMod is not null) { queue.Enqueue((localMod, ep)); continue; }
            if (available.Contains(ep)) continue;
            if (PullProviding(ep, crossModuleOnly: false)
                && FindDefiningModule(definedOf, ep) is { } pulledMod)
                queue.Enqueue((pulledMod, ep));
        }

        // A module that stays in the bundle is there whole, and the link
        // walks every predicate of it (the reachability walk's second
        // round): what those call is pulled here as what the entries reach
        // is, or the walk finds the callee in no linked object. A module
        // stays when something reaches it or when it has initialization
        // goals to run.
        var keptWhole = new HashSet<string>();
        while (true)
        {
        while (queue.Count > 0)
        {
            var (curMod, curPred) = queue.Dequeue();
            if (!reached.Add((curMod, curPred))) continue;

            if (entered.Add(curMod) && included.TryGetValue(curMod, out var firstVisit))
            {
                foreach (var el in firstVisit.EnsureLinked)
                    ResolveEdge(curMod, el);
                foreach (var qr in firstVisit.QualifiedRefs)
                    if (PullModule(qr.Module))
                        queue.Enqueue((qr.Module, new PredicateRef(qr.Name, qr.Arity)));
                // What it imports is reached, called or not, as in the main walk.
                foreach (var imp in firstVisit.Imports)
                    if (PullModule(imp.Source)) queue.Enqueue((imp.Source, imp.Pred));
                foreach (var dep in firstVisit.LibraryDeps)
                    if (!dep.Baked && PullModule(dep.LibName))
                        foreach (var p in dep.Filter ?? included[dep.LibName].Exports)
                            queue.Enqueue((dep.LibName, p));
            }

            if (!included.TryGetValue(curMod, out var modObj)) continue;
            if (!modObj.CallGraph.TryGetValue(curPred, out var edges)) continue;
            foreach (var e in edges)
                ResolveEdge(curMod, e.Target);
        }
            foreach (var (name, o) in included)
            {
                if (!entered.Contains(name) && o.InitializationGoals.Count == 0) continue;
                if (!keptWhole.Add(name)) continue;
                foreach (var d in o.Defined)
                    if (!reached.Contains((name, d.Indicator)))
                        queue.Enqueue((name, d.Indicator));
            }
            if (queue.Count == 0) break;
        }

        if (pulled.Count == 0) return explicitObjects;
        var result = new List<ShmoObject>(explicitObjects.Count + pulled.Count);
        result.AddRange(explicitObjects);
        result.AddRange(pulled);
        return result;
    }

    private static string? FindDefiningModule(
        Dictionary<string, HashSet<PredicateRef>> definedOf, PredicateRef pred)
    {
        foreach (var kv in definedOf)
            if (kv.Value.Contains(pred)) return kv.Key;
        return null;
    }

    /// <summary>Serialises <paramref name="bundle"/> straight to bytes
    /// without re-validating via <see cref="BundleWriter.ToBytes"/>'s
    /// consult pass. Mirrors that writer's on-disk layout (see
    /// <see cref="BundleFormat"/>).</summary>
    private static byte[] SerialiseBundle(Bundle bundle)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        bw.Write(BundleFormat.Magic);
        bw.Write((uint)BundleFormat.CurrentVersion);
        // Must match BundleWriter.ToBytes byte for byte — see the note there.
        BundleFormat.WriteGeneratorVersion(bw);
        bw.Write(bundle.ArityCompat);
        bw.Write((uint)bundle.Entries.Count);
        foreach (var e in bundle.Entries)
        {
            WriteString(bw, e.ModuleName);
            WriteString(bw, e.Source);
            byte[] compiled = e.CompiledBytecode ?? Array.Empty<byte>();
            bw.Write((uint)compiled.Length);
            bw.Write(compiled);
            byte[] compiledIl = e.CompiledIl ?? Array.Empty<byte>();
            bw.Write((uint)compiledIl.Length);
            bw.Write(compiledIl);
            // V2+: per-predicate visibility metadata. The source-less
            // LoadBundle path reads this list to populate
            // a ModuleManifest without re-consulting source.
            bw.Write((uint)e.Defined.Count);
            foreach (var d in e.Defined)
            {
                WriteString(bw, d.Indicator.Name);
                bw.Write((uint)d.Indicator.Arity);
                bw.Write((byte)d.Visibility);
            }
            // V3+: per-entry IL patch + entries tables.
            // This direct linker path skips the BundleWriter.ToBytes
            // sub-engine validation pass, so it never emits IL — both
            // tables are empty here.
            byte[] patches = e.CompiledIlPatches ?? Array.Empty<byte>();
            bw.Write((uint)patches.Length);
            bw.Write(patches);
            byte[] ilEntries = e.CompiledIlEntries ?? Array.Empty<byte>();
            bw.Write((uint)ilEntries.Length);
            bw.Write(ilEntries);
            // Dynamic seeds trailer.
            bw.Write((uint)e.DynamicSeeds.Count);
            foreach (var seed in e.DynamicSeeds)
            {
                WriteString(bw, seed.Indicator.Name);
                bw.Write((uint)seed.Indicator.Arity);
                bw.Write(seed.Multifile);
                bw.Write((uint)seed.EncodedClauses.Count);
                foreach (var enc in seed.EncodedClauses)
                {
                    bw.Write((uint)enc.Length);
                    bw.Write(enc);
                }
            }
            // Native-blocks trailer (ADR-022). Shared serialiser so this in-line
            // writer and BundleWriter emit byte-identical sections.
            BundleWriter.WriteNativeBlocks(bw, e.NativeBlocks);
            // Native interop trailer (ADR-024): :- native indicators + :- c decls.
            BundleWriter.WriteNativeInterop(bw, e.NativeFunctions, e.NativeDecls);
            // Operator trailer.
            BundleWriter.WriteOperators(bw, e.Operators);
            BundleWriter.WriteFlags(bw, e.Flags);
            BundleWriter.WriteInitializationGoals(bw, e.InitializationGoals);
            // ADR-038 — export-qualification trailer (shared serialiser).
            BundleWriter.WriteExportQualification(bw, e);
        }
        // Foreign-assemblies trailer. Must mirror
        // BundleWriter.ToBytes's section exactly so a bundle
        // round-trips through either writer identically.
        bw.Write((uint)bundle.ForeignAssemblies.Count);
        foreach (var asmName in bundle.ForeignAssemblies)
            WriteString(bw, asmName);
        // ADR-024 native-libraries trailer (--native-dll). Mirrors
        // BundleWriter.ToBytes exactly so either writer round-trips identically.
        bw.Write((uint)bundle.NativeLibraries.Count);
        foreach (var libName in bundle.NativeLibraries)
            WriteString(bw, libName);
        // Snapshot presence byte — part of the single supported
        // layout (the format is frozen: every section unconditional).
        // A linker-produced bundle never carries a save-state snapshot.
        bw.Write((byte)0);
        // Librarian archive trailer (shumway-lib) — always empty here: the
        // linker stores its modules as post-link Entries, never as archive
        // members. Written so a linker bundle and a librarian bundle share
        // one on-disk layout (BundleReader reads this section either way).
        bw.Write((uint)bundle.ArchiveMembers.Count);
        foreach (var member in bundle.ArchiveMembers)
        {
            WriteString(bw, member.FileName);
            bw.Write((uint)member.ShmoBytes.Length);
            bw.Write(member.ShmoBytes);
        }
        // Wasm-modules trailer (--wasm). Mirrors BundleWriter.ToBytes exactly.
        bw.Write((uint)bundle.WasmModules.Count);
        foreach (var module in bundle.WasmModules)
        {
            bw.Write((uint)module.Length);
            bw.Write(module);
        }
        // Engine-libraries trailer. Mirrors BundleWriter.ToBytes exactly.
        bw.Write((uint)bundle.EngineLibraries.Count);
        foreach (var name in bundle.EngineLibraries)
            WriteString(bw, name);
        // Dynamic-libraries trailer. Mirrors BundleWriter.ToBytes exactly.
        bw.Write((uint)bundle.DynamicLibraries.Count);
        foreach (var lib in bundle.DynamicLibraries)
        {
            WriteString(bw, lib.Name);
            bw.Write((uint)lib.Uses.Count);
            foreach (var use in lib.Uses)
            {
                WriteString(bw, use.Module);
                WriteString(bw, use.Name);
                bw.Write((uint)use.Arity);
            }
        }
        bw.Flush();
        // compress the body (everything after magic+version).
        return BundleFormat.FinalizeImage(ms.ToArray(), bundle.Recipe);
    }

    private static void WriteString(BinaryWriter bw, string s)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(s);
        bw.Write((uint)bytes.Length);
        bw.Write(bytes);
    }

    /// <summary>GetTypes that tolerates partial loader
    /// failures. Defensive: a foreign DLL may reference types we
    /// don't have, so plain Assembly.GetTypes() can throw
    /// ReflectionTypeLoadException — recover the types that did
    /// resolve and keep going. The linker only needs to see
    /// [PrologPredicate]-decorated methods on resolved types.</summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Only called on an assembly a link is given, loaded from disk.")]
    private static IEnumerable<Type> SafeGetTypes(System.Reflection.Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (System.Reflection.ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null).Cast<Type>();
        }
    }
}
