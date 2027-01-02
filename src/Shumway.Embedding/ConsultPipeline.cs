using System.Collections.Immutable;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Lexer;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Interpreter;

namespace Shumway.Embedding;

/// <summary>
/// The consult pipeline (extracted component): file / string consult and
/// reconsult, the transform chain (directives, tabling, native blocks,
/// implicit dynamics), module bookkeeping and the live-consult path that
/// pushes freshly consulted dynamic clauses into a running query's
/// dispatch. First-stage extraction: back-references the owning engine (E);
/// the seam narrows in a later pass.
/// </summary>
internal sealed class ConsultPipeline
{
    private readonly PrologEngine E;
    public ConsultPipeline(PrologEngine engine) => E = engine;

    /// <summary>Loads Prolog source. The first <c>:- module(name).</c>
    /// directive in the source (if any) chooses the target module — re-consulting
    /// the same module replaces its previous contents. Source with no module
    /// directive appends to the default <see cref="PrologEngine.DefaultModuleName"/>
    /// module.
    ///
    /// <para>The call drives the source through <see cref="ClauseReader"/> once
    /// up front so any <c>:- op</c> declarations take effect immediately; the
    /// returned clause stream is sorted into module-local storage and a final
    /// compile happens at query time.</para></summary>
    /// <summary>public file-loading entry, the embedding-API
    /// counterpart of the REPL's local <c>ConsultFile</c> and the
    /// <c>consult/1</c> / <c>reconsult/1</c> builtins. Routes by
    /// extension: <c>.shum</c> goes through
    /// <see cref="E.LoadBundle(string)"/> (precompiled bytecode + maybe
    /// IL), everything else is read as text and handed to
    /// <see cref="ConsultString"/>.
    ///
    /// <para>Throws <see cref="System.IO.FileNotFoundException"/> if the
    /// path doesn't exist (callers — including the <c>consult/1</c>
    /// builtin — translate to ISO <c>existence_error(source_sink, _)</c>).
    /// Source-level parse / compile errors propagate as
    /// <see cref="PrologRuntimeException"/>.</para></summary>
    // Full paths consulted via ConsultFile — so a use_module/1 import of an
    // already-loaded file is a no-op instead of a re-consult (which would
    // double the file's clauses).


    public void ConsultFile(string path) => ConsultFile(path, intoModule: null);

    /// <summary>As <see cref="ConsultFile(string)"/>; with
    /// <paramref name="intoModule"/>, a file without a module directive loads
    /// into that module (<c>M:consult(File)</c>, ADR-038 amendment point 8),
    /// which is created, of the modern world, when nothing defined it.</summary>
    internal void ConsultFile(string path, string? intoModule)
    {
        ArgumentNullException.ThrowIfNull(path);
        path = ResolveSourcePath(path, E._flags.ArityCompat);
        if (path.EndsWith(".shum", StringComparison.OrdinalIgnoreCase))
        {
            E.RecordingImport(() => E.LoadBundleDirectiveText("consult", path), () =>
            {
                E.LoadBundleLinkingLive(() => E.LoadBundleFile(path));
                E.ImportLoadedBundleIntoUser();
            });
            return;
        }
        try { LoadSourceFile(path, reconsult: false, intoModule); }
        catch (Shumway.Compiler.Parsing.ParseException ex) { throw AsSyntaxError(ex); }
    }

    /// <summary>As <see cref="ConsultFile(string)"/>, for a file the toolchain
    /// compiles as a module: one without a module directive is the module
    /// <paramref name="moduleName"/>, as a source-carrying bundle entry is.</summary>
    internal void ConsultFileAsModule(string path, string moduleName)
    {
        ArgumentNullException.ThrowIfNull(path);
        path = ResolveSourcePath(path);
        try { LoadSourceFile(path, reconsult: false, intoModule: null, moduleNameFallback: moduleName); }
        catch (Shumway.Compiler.Parsing.ParseException ex) { throw AsSyntaxError(ex); }
    }

    /// <summary>A parse failure crossing out of a consult becomes a proper ISO
    /// <c>syntax_error</c> ball (the position rides in the message), so the
    /// top level reports it as an error and <c>catch/3</c> can take it — it
    /// used to escape as the raw .NET exception, uncatchable from Prolog.
    /// Only strict consults (compile-time tooling) let one out at all; a
    /// runtime consult recovers per clause — see <see cref="ReadRecovering"/>.</summary>
    private static Exception AsSyntaxError(Shumway.Compiler.Parsing.ParseException ex)
        => ex.RepresentationFlaw is { } flaw
            ? new Shumway.Core.PrologRuntimeException("representation_error", flaw)
            : new Shumway.Core.PrologRuntimeException("syntax_error", ex.Message);

    /// <summary>SWI-style extension defaulting: <c>consult(algo)</c> with no
    /// extension resolves to <c>algo.pl</c> when <c>algo</c> itself does not
    /// exist but <c>algo.pl</c> does; under <paramref name="arity"/>,
    /// Arity's <c>algo.ari</c> is looked for before it. An existing exact
    /// path, or any path that already carries an extension, is untouched.</summary>
    internal string ResolveSourcePath(string path, bool arity = false)
    {
        if (E.SourceFileExists(path) || Path.HasExtension(path)) return path;
        if (arity && E.SourceFileExists(path + ".ari")) return path + ".ari";
        string withPl = path + ".pl";
        return E.SourceFileExists(withPl) ? withPl : path;
    }

    /// <summary>The shared body of consulting and RE-consulting a source file:
    /// everything that makes loading it a file rather than a string — the
    /// directory its relative paths resolve against, the name
    /// <c>prolog_load_context</c> reports, the debugger's file identity, and the
    /// record that it was loaded and when.</summary>
    private void LoadSourceFile(string path, bool reconsult, string? intoModule = null,
        string? moduleNameFallback = null)
    {
        bool wasLoaded = E.IsFileLoaded(path);
        E.NoteFileLoaded(path);
        // ISO include/1 — `:- include('lib/x.pl')` resolves relative to the
        // including file's directory, so consulting a file records its
        // directory for the duration of the consult (restored after: a
        // nested ConsultFile from an initialization goal must not leak).
        string? prevBase = E._consultBaseDir;
        E._consultBaseDir = Path.GetDirectoryName(E._directory.FullPath(path));
        // prolog_load_context(file, _) / (source, _).
        string? prevLoadFile = E._currentLoadFile;
        try { E._currentLoadFile = E._directory.FullPath(path); } catch { E._currentLoadFile = path; }
        var loading = new LoadingFile(E._currentLoadFile);
        // ADR-035 — stop sites compiled during this consult are stamped with this
        // file, so a debugger can map a breakpoint in foo.pl back to them.
        int prevFile = E._debugFileId;

        // The full path, resolved against the ENGINE's directory — which is the only process
        // that knows it. `shumway --debug Blint.pl` run in c:\temp consults c:\temp\Blint.pl,
        // and if a frame says only "Blint.pl" the debugger has to guess where that is: it
        // resolves it against its own directory (Visual Studio's), finds no such file, matches
        // no module, and shows the frame grey — no language, no source, nothing to click. The
        // engine knows; it should say. (DebugSiteTable identifies a file by its base name, so
        // a breakpoint the editor sets still binds — but the name it reports is now one anybody
        // can find.)
        string debugPath = path;
        try { debugPath = E._directory.FullPath(path); }
        catch (Exception) { /* unresolvable — the name as given is the best we have */ }
        E._debugFileId = DebugSiteTable.InternFile(debugPath);

        // And the debugger is told about the file, now, whether or not anything ever stops in
        // it. A breakpoint binds against a module and a module is a file: until the debugger
        // knows the name, the frames of that file have no module, so they are grey, carry no
        // language, and open nothing when clicked. It used to learn the names only from the
        // command line (a launch) or from the frames of a stop that had already happened — so
        // a file consulted from the top level (`?- [blint].`) was invisible until the second
        // time the program stopped. The engine knows which files it loaded; it should say so.
        if (E.DebugSession is not null)
            Debugging.ShumwayDebugHelper.NoteSourceFile(path);
        try
        {
            string fullPath = E._directory.FullPath(path);
            E._loadingFiles.Add(loading);
            ConsultStringInner(
                E.SourceInMemory(fullPath)
                    ?? Shumway.Core.TextFile.ReadAllText(path, E._flags.DefaultTextEncoding),
                recordInHistory: true,
                moduleNameFallback: moduleNameFallback ?? intoModule,
                reconsult: reconsult,
                intoModule: intoModule is not null,
                file: loading);
        }
        catch (Exception ex) when (ex is not IRunExit)
        {
            // A load that threw is not the load: asked for again, it runs again.
            E.NoteLoadFailed(path, wasLoaded);
            throw;
        }
        finally
        {
            E._loadingFiles.Remove(loading);
            E._consultBaseDir = prevBase;
            E._debugFileId = prevFile;
            E._currentLoadFile = prevLoadFile;
        }
    }

    /// <summary>ADR-035 — functors a <c>:- disable_debug.</c> region covered.
    /// Engine-wide (fids are global) and additive across consults: a predicate is
    /// either debuggable or it isn't, whichever file it came from.</summary>


    /// <summary>ADR-035 — the <c>Name/Arity</c> of a clause's head, or false for
    /// anything that is not one.</summary>
    internal static bool TryReadClauseHead(Clause clause, out (string Name, int Arity) spec)
    {
        Term head = clause.Term is CompoundTerm { Functor: ":-", Args.Length: 2 } rule
            ? rule.Args[0]
            : clause.Term;
        switch (head)
        {
            case AtomTerm a: spec = (a.Name, 0); return true;
            case CompoundTerm c: spec = (c.Functor, c.Args.Length); return true;
            default: spec = default; return false;
        }
    }

    /// <summary>Where a clause is being loaded, for ADR-059's table.</summary>
    internal enum HeadContext
    {
        /// <summary>The prelude itself: it defines the system's predicates.</summary>
        Prelude,
        /// <summary>A program file without a module: the global module.</summary>
        GlobalProgram,
        /// <summary>A library or dialect shim loading into the global module.</summary>
        GlobalLibrary,
        /// <summary>A named module.</summary>
        Module,
    }

    /// <summary>ADR-059: drops the clauses whose head is a system predicate the
    /// context may not define, reporting each through the warnings channel as
    /// the error assertz/1 raises for the same head, and loads the rest.
    /// Control constructs and ISO builtins: never; a dialect-tagged library
    /// that defines one is another system's implementation of the standard,
    /// so its clauses are dropped without a report. Engine builtins: only in a
    /// module or a library. Library predicates: anywhere, with a warning when a
    /// program file in the global module redefines one, which is recorded so
    /// the introspection reports the program's definition.</summary>
    private List<Clause> DropProtectedHeads(List<Clause> clauses, HeadContext context)
    {
        if (context == HeadContext.Prelude) return clauses;
        List<Clause>? kept = null;
        HashSet<int>? warned = null;
        for (int i = 0; i < clauses.Count; i++)
        {
            bool bad = false;
            if (TryReadClauseHead(clauses[i], out var spec))
            {
                int fid = FunctorTable.Intern(
                    AtomTable.Intern(spec.Name, permanent: true).Id, spec.Arity);
                switch (HeadVerdict(fid, context))
                {
                    case HeadRule.Refuse:
                        bad = true;
                        E.Warn($"error: no permission to modify static procedure "
                             + $"({spec.Name})/{spec.Arity} — clause ignored");
                        break;
                    case HeadRule.Drop:
                        bad = true;
                        break;
                    case HeadRule.Attached:
                        bad = true;
                        if ((warned ??= new HashSet<int>()).Add(fid)
                            && E.AttachedOffering(fid) is var (module, library))
                            E.Warn($"error: {spec.Name}/{spec.Arity} is defined by module {module} "
                                 + $"of bundle({library}); clause ignored");
                        break;
                    case HeadRule.Redefine:
                        if ((warned ??= new HashSet<int>()).Add(fid)
                            && E._redefinedFunctors.Add(fid))
                        {
                            string where = E._currentLoadFile is { } f
                                ? System.IO.Path.GetFileName(f) : "this source";
                            E.Warn($"% {spec.Name}/{spec.Arity}: the definition in {where} overrides "
                                 + (E.SystemKindOf(fid) is Shumway.Builtins.PredicateKind.Library
                                     ? "the library predicate" : "the engine's predicate"));
                        }
                        break;
                }
            }
            if (bad) kept ??= new List<Clause>(clauses.GetRange(0, i));
            else kept?.Add(clauses[i]);
        }
        return kept ?? clauses;
    }

    internal enum HeadRule { Allow, Refuse, Drop, Redefine, Attached }

    private HeadRule HeadVerdict(int fid, HeadContext context)
    {
        // ADR-075: a name an attached library offers is that library's.
        if (context == HeadContext.GlobalProgram && E.AttachedOffering(fid) is not null)
            return HeadRule.Attached;
        var kind = E.SystemKindOf(fid);
        if (kind is null) return HeadRule.Allow;
        // The global hooks are designed to be defined by user code, and a
        // predicate the user already made dynamic is theirs (a `:- dynamic`
        // of a protected name is refused as its clauses are).
        return RuleOf(kind.Value, PrologEngine.IsEngineControlFunctor(fid), context,
            E._flags.ArityCompat, E.ActiveLibraryDialect is not null,
            userMayDefine: PrologEngine.IsGlobalHookFunctor(fid) || E._dynStore.IsDynamic(fid));
    }

    /// <summary>ADR-059 point 2's table, for a system predicate of the kind
    /// given. A dialect-tagged library's definition of what no module
    /// defines is dropped without a report.</summary>
    internal static HeadRule RuleOf(Shumway.Builtins.PredicateKind kind, bool engineControl,
        HeadContext context, bool arityCompat, bool dialect, bool userMayDefine)
    {
        // ADR-059 (Arity amendment): under arity_compat the program's
        // definition of anything but a control construct is the program's.
        bool arityProgram = arityCompat && context == HeadContext.GlobalProgram;
        if (NoModuleDefines(kind, engineControl, arityProgram))
            return dialect ? HeadRule.Drop : HeadRule.Refuse;
        if (context != HeadContext.GlobalProgram || userMayDefine) return HeadRule.Allow;
        return kind == Shumway.Builtins.PredicateKind.Library || arityProgram
            ? HeadRule.Redefine : HeadRule.Refuse;
    }

    /// <summary>The table's first row: ISO makes control constructs and its
    /// builtins static, so no module, library or hook adds clauses to
    /// them.</summary>
    internal static bool NoModuleDefines(Shumway.Builtins.PredicateKind kind, bool engineControl,
        bool arityProgram)
        => kind is Shumway.Builtins.PredicateKind.Control || engineControl
            || (kind is Shumway.Builtins.PredicateKind.Iso && !arityProgram);

    // ---- ADR-055: clauses for another module ------------------------------

    /// <summary>The key a source's contributions to other modules are kept
    /// under: its module for a module file, its file (or the string buffer)
    /// otherwise.</summary>
    private string ForeignSourceKey(string moduleName, bool isModuleSource)
        => isModuleSource ? "module:" + moduleName : "file:" + (E._currentLoadFile ?? "");

    /// <summary><c>M:Head :- Body</c>, <c>M:Head</c> or <c>M:Head --&gt; Body</c>
    /// with <c>M</c> an atom: the innermost qualifying module and the clause
    /// without it. False for any other clause.</summary>
    private static bool TrySplitForeignHead(Clause clause, out string target, out Clause local)
    {
        target = "";
        local = clause;
        Term term = clause.Term;
        Term head;
        Term? body = null;
        string? wrapper = null;
        if (term is CompoundTerm { Functor: ":-" or "-->", Args.Length: 2 } rule)
        {
            head = rule.Args[0];
            body = rule.Args[1];
            wrapper = rule.Functor;
        }
        else head = term;
        if (head is not CompoundTerm { Functor: ":", Args: [AtomTerm, _] }) return false;
        while (head is CompoundTerm { Functor: ":", Args: [AtomTerm mod, var inner] })
        {
            target = mod.Name;
            head = inner;
        }
        if (head is not (AtomTerm or CompoundTerm)) return false;
        Term newTerm = wrapper is null
            ? head
            : new CompoundTerm(wrapper, new[] { head, body! }) { Position = term.Position };
        local = new Clause(clause.Kind, newTerm, clause.Position);
        return true;
    }

    /// <summary>The clauses a foreign definition compiles to, their bodies run
    /// in <paramref name="sourceModule"/>: a grammar rule is translated first,
    /// since its non-terminals are goals of the source module too.</summary>
    private List<Clause> PrepareForeignClauses(Clause local, string sourceModule)
    {
        var result = new List<Clause>();
        IReadOnlyList<Clause> parts = local.Kind == ClauseKind.DcgRule
            ? Shumway.Compiler.Parsing.DcgTransform.Apply(new[] { local }, failFast: !E._flags.DebugCodegen)
            : new[] { local };
        foreach (var c in parts)
        {
            if (c.Term is CompoundTerm { Functor: ":-", Args: [var h, var b] } r)
                result.Add(new Clause(ClauseKind.Rule,
                    new CompoundTerm(":-", new[] { h, QualifyBody(b, sourceModule) })
                        { Position = r.Position },
                    c.Position));
            else result.Add(c);
        }
        return result;
    }

    /// <summary>A body whose goals resolve in <paramref name="module"/>
    /// wherever the clause is compiled: each goal written <c>module:Goal</c>,
    /// through the control constructs (the cut left as it is) and into the
    /// goal arguments of the meta-predicates. A builtin is global and is not
    /// qualified itself; a goal already qualified keeps its own module.</summary>
    internal Term QualifyBody(Term body, string module)
        => Shumway.Compiler.Parsing.GoalTreeRewrite.Apply(body,
            c => c.Args.Length == 2 && c.Functor is "," or ";" or "->" or "*->",
            g => QualifyGoal(g, module));

    private Term QualifyGoal(Term goal, string module)
    {
        Term Q(Term t) => new CompoundTerm(":", new[] { (Term)new AtomTerm(module), t })
            { Position = t.Position };
        switch (goal)
        {
            case VarTerm:
                return Q(goal);
            case AtomTerm { Name: "!" }:
                return goal;
            case CompoundTerm { Functor: ":", Args: [AtomTerm, _] }:
                return goal;
            case AtomTerm a:
                return IsGlobalGoal(a.Name, 0) ? goal : Q(goal);
            case CompoundTerm c:
            {
                Term[]? args = null;
                var spec = MetaArgumentSpec(c.Functor, c.Args.Length);
                if (spec is not null)
                    for (int i = 0; i < c.Args.Length; i++)
                    {
                        Term q = spec[i] switch
                        {
                            MetaArg.Goal => QualifyBody(c.Args[i], module),
                            MetaArg.Caret => QualifyUnderCaret(c.Args[i], module),
                            MetaArg.Closure => c.Args[i] is CompoundTerm { Functor: ":", Args: [AtomTerm, _] }
                                ? c.Args[i] : Q(c.Args[i]),
                            _ => c.Args[i],
                        };
                        if (ReferenceEquals(q, c.Args[i])) continue;
                        args ??= (Term[])c.Args.Clone();
                        args[i] = q;
                    }
                Term g2 = args is null ? c : new CompoundTerm(c.Functor, args) { Position = c.Position };
                return IsGlobalGoal(c.Functor, c.Args.Length) ? g2 : Q(g2);
            }
            default:
                return goal;
        }
    }

    // bagof/setof: `V^Goal` keeps its variables outside the qualification.
    private Term QualifyUnderCaret(Term t, string module)
    {
        if (t is CompoundTerm { Functor: "^", Args: [var v, var g] } caret)
            return new CompoundTerm("^", new[] { v, QualifyUnderCaret(g, module) })
                { Position = caret.Position };
        return QualifyBody(t, module);
    }

    private enum MetaArg { None, Goal, Caret, Closure }

    /// <summary>The goal-carrying arguments of a goal: from its
    /// <c>meta_predicate</c> declaration when it has one, else from the ISO
    /// meta-predicates. A spec 0 argument is a goal; 1 to 9 a closure called
    /// with extra arguments; <c>^</c> a bagof/setof goal.</summary>
    private MetaArg[]? MetaArgumentSpec(string name, int arity)
    {
        int fid = FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
        if (E._metaPredicateTemplates.TryGetValue(fid, out Term? template)
            && template is CompoundTerm t && t.Args.Length == arity)
        {
            var spec = new MetaArg[arity];
            bool any = false;
            for (int i = 0; i < arity; i++)
            {
                spec[i] = t.Args[i] switch
                {
                    IntTerm { Value: 0 } => MetaArg.Goal,
                    IntTerm { Value: > 0 and <= 9 } => MetaArg.Closure,
                    AtomTerm { Name: "^" } => MetaArg.Caret,
                    _ => MetaArg.None,
                };
                any |= spec[i] != MetaArg.None;
            }
            return any ? spec : null;
        }
        MetaArg G = MetaArg.Goal, N = MetaArg.None;
        return (name, arity) switch
        {
            ("\\+", 1) or ("once", 1) or ("ignore", 1) or ("not", 1) or ("call", 1) => new[] { G },
            ("call", >= 2 and <= 8) => Prepend(MetaArg.Closure, arity),
            ("findall", 3) => new[] { N, G, N },
            ("findall", 4) => new[] { N, G, N, N },
            ("bagof", 3) or ("setof", 3) => new[] { N, MetaArg.Caret, N },
            ("aggregate_all", 3) => new[] { N, G, N },
            ("forall", 2) => new[] { G, G },
            ("catch", 3) => new[] { G, N, G },
            ("call_cleanup", 2) => new[] { G, G },
            ("setup_call_cleanup", 3) => new[] { G, G, G },
            _ => null,
        };
        static MetaArg[] Prepend(MetaArg first, int n)
        {
            var a = new MetaArg[n];
            a[0] = first;
            return a;
        }
    }

    /// <summary>A goal the compiler lowers where it is written: no clause for
    /// its name is ever what a call of it runs.</summary>
    internal static bool IsLoweredGoal(string name, int arity)
        => (name, arity) is ("true", 0) or ("fail", 0) or ("false", 0) or ("\\+", 1)
            or ("call", >= 1 and <= 8) or ("findall", 3) or ("findall", 4) or ("bagof", 3)
            or ("setof", 3) or ("forall", 2) or ("catch", 3) or ("once", 1) or ("ignore", 1)
            or ("not", 1) or ("aggregate_all", 3) or ("ifthen", 2) or ("ifthenelse", 3);

    /// <summary>A goal whose name means the same in every module: a builtin, a
    /// control construct, one of the ISO meta-predicates the compiler lowers
    /// itself. Qualifying it would only hide it from those lowerings.</summary>
    private static bool IsGlobalGoal(string name, int arity)
    {
        if (IsLoweredGoal(name, arity)) return true;
        int fid = FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
        return Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _);
    }

    /// <summary>Adds this source's static foreign clauses to their modules'
    /// manifests (a missing module is created), after withdrawing what the
    /// same source gave before when <paramref name="withdraw"/> (a reload).
    /// A clause for a protected procedure in the global module is refused
    /// as it is in a file of that module.</summary>
    private Dictionary<string, HashSet<int>>? CommitForeignClauses(string sourceKey, bool withdraw,
        List<(string Target, Clause Clause)>? foreign, bool globalModuleProtected,
        out Dictionary<string, int>? addedFrom)
    {
        addedFrom = null;
        bool changed = false;
        // The predicates of other modules this source gave clauses to or took
        // them from, by module.
        Dictionary<string, HashSet<int>>? touched = null;
        void Touch(string module, int fid)
        {
            touched ??= new Dictionary<string, HashSet<int>>();
            if (!touched.TryGetValue(module, out var fids)) touched[module] = fids = new HashSet<int>();
            fids.Add(fid);
        }
        if (withdraw)
            for (int i = E._foreignClauses.Count - 1; i >= 0; i--)
            {
                var (src, tgt, old) = E._foreignClauses[i];
                if (src != sourceKey) continue;
                Touch(tgt, HeadFunctorIdOf(old));
                if (E._modules.TryGetValue(tgt, out var tm))
                    for (int k = tm.Clauses.Count - 1; k >= 0; k--)
                        if (ReferenceEquals(tm.Clauses[k], old))
                        {
                            tm.Clauses.RemoveAt(k);
                            E.StaticClausesEdited(tm);
                            break;
                        }
                E._foreignClauses.RemoveAt(i);
                changed = true;
            }
        if (foreign is not null)
        {
            var byTarget = new Dictionary<string, List<Clause>>();
            foreach (var (tgt, c) in foreign)
            {
                if (!byTarget.TryGetValue(tgt, out var list)) byTarget[tgt] = list = new List<Clause>();
                list.Add(c);
            }
            foreach (var (tgt, list0) in byTarget)
            {
                var list = DropProtectedHeads(list0,
                    tgt != PrologEngine.DefaultModuleName ? HeadContext.Module
                    : globalModuleProtected ? HeadContext.GlobalProgram
                    : HeadContext.GlobalLibrary);
                if (list.Count == 0) continue;
                if (!E._modules.TryGetValue(tgt, out var tm))
                    E._modules[tgt] = tm = new ModuleManifest(tgt) { NamedOnly = true };
                // A predicate another source defined in tgt is redefined, as
                // SICStus does: its clauses go. A multifile (or dynamic) one
                // never gets here, it accumulates in the dynamic store.
                var defined = new HashSet<int>();
                foreach (var c in list) defined.Add(HeadFunctorIdOf(c));
                foreach (int fid in defined)
                {
                    Touch(tgt, fid);
                    if (RemoveDefinitionFromOtherSources(tm, fid, sourceKey) is { } previous)
                        WarnRedefined(tgt, fid, sourceKey, previous);
                }
                (addedFrom ??= new Dictionary<string, int>())[tgt] = tm.Clauses.Count;
                foreach (var c in list)
                {
                    tm.Clauses.Add(c);
                    E._foreignClauses.Add((sourceKey, tgt, c));
                }
                changed = true;
            }
        }
        if (!changed) return touched;
        E._skipCompileMergedCache = null;
        // A deferred load keeps the static link: the goal links what changed
        // into its buffer, and the adoption reads the link (ADR-015, clause
        // selection amendment).
        if (!E.DefersLoad(E._consultDepth)) E._staticLink = null;
        E.DropStaticClauseCaches();
        E._hookIndexValid = false;
        if (E._liveConsultEngine is null) E.InvalidatePersistent();
        return touched;
    }

    /// <summary>Removes the clauses of <paramref name="fid"/> in
    /// <paramref name="target"/> that a source other than
    /// <paramref name="sourceKey"/> gave it, the target's own included.
    /// Returns a description of the source they came from, or null when
    /// there were none.</summary>
    private string? RemoveDefinitionFromOtherSources(ModuleManifest target, int fid, string sourceKey)
    {
        string? previous = null;
        for (int k = target.Clauses.Count - 1; k >= 0; k--)
        {
            Clause c = target.Clauses[k];
            if (c.Kind == ClauseKind.Directive || HeadFunctorIdOf(c) != fid) continue;
            int entry = E._foreignClauses.FindIndex(f => ReferenceEquals(f.Clause, c));
            string from = entry >= 0 ? E._foreignClauses[entry].Source : "module:" + target.Name;
            if (from == sourceKey) continue;
            target.Clauses.RemoveAt(k);
            E.StaticClausesEdited(target);
            if (entry >= 0) E._foreignClauses.RemoveAt(entry);
            previous = from;
        }
        return previous;
    }

    /// <summary>The code of <paramref name="module"/> that calls a predicate
    /// the clauses from <paramref name="firstAdded"/> on make local to the
    /// module, where the module resolved it elsewhere before (an import, a
    /// library predicate, a builtin a program may redefine, another module's
    /// public one), or one of <paramref name="imported"/>, which the load
    /// imports into the module, or one of <paramref name="withdrawn"/> the
    /// module no longer defines and resolves elsewhere: its static clauses before
    /// <paramref name="firstAdded"/>, and the dynamic predicates whose rules
    /// it compiles. A clause calls it when it holds the name anywhere, as a
    /// goal or as a closure. <paramref name="had"/> holds the heads the module
    /// had besides the clauses before <paramref name="firstAdded"/>: a module
    /// loaded again had the ones of its last load.</summary>
    private (List<Clause>? Statics, List<int>? Dynamics, HashSet<string>? Names) ShadowedCallers(
        string module, int firstAdded, HashSet<int>? had, List<int>? imported, HashSet<int>? withdrawn)
    {
        if (!E._modules.TryGetValue(module, out var manifest)
            || (firstAdded >= manifest.Clauses.Count && imported is null && withdrawn is null))
            return (null, null, null);
        // The heads the module had: asked last, and only for a name the other
        // tests leave. Not taken up front: that is the module's size per load,
        // in a set large enough to land in the large object heap.
        HashSet<int>? before = null;
        bool Had(int fid)
        {
            if (before is null)
            {
                E.ShadowHeadScans++;
                before = had is null ? new HashSet<int>() : new HashSet<int>(had);
                for (int i = 0; i < firstAdded; i++)
                    if (manifest.Clauses[i].Kind != ClauseKind.Directive)
                        before.Add(HeadFunctorIdOf(manifest.Clauses[i]));
            }
            return before.Contains(fid);
        }
        HashSet<string>? names = null;
        var seen = new HashSet<int>();
        for (int i = firstAdded; i < manifest.Clauses.Count; i++)
        {
            var c = manifest.Clauses[i];
            if (c.Kind == ClauseKind.Directive) continue;
            int fid = HeadFunctorIdOf(c);
            if (!seen.Add(fid) || manifest.PublicFunctors.Contains(fid)
                || PrologEngine.IsGlobalHookFunctor(fid))
                continue;
            // A name user's code called with nothing behind it is user's own now.
            if (!E.ResolvesOutsideModule(module, fid)
                && !(E.BareCallsOf(module) is { } bare && bare.Contains(fid)))
                continue;
            if (Had(fid)) continue;
            var (atomId, _) = FunctorTable.Lookup(fid);
            if (AtomTable.GetById(atomId)?.Name is { } name) (names ??= new HashSet<string>()).Add(name);
        }
        // An import the module's own definition hides changes nothing.
        if (imported is not null)
            foreach (int fid in imported)
            {
                if (!seen.Add(fid) || Had(fid)) continue;
                var (atomId, _) = FunctorTable.Lookup(fid);
                if (AtomTable.GetById(atomId)?.Name is { } name) (names ??= new HashSet<string>()).Add(name);
            }
        if (withdrawn is not null)
        {
            var heads = new HashSet<int>();
            foreach (var c in manifest.Clauses)
                if (c.Kind != ClauseKind.Directive) heads.Add(HeadFunctorIdOf(c));
            foreach (int fid in withdrawn)
            {
                if (heads.Contains(fid) || !seen.Add(fid) || !E.ResolvesOutsideModule(module, fid)) continue;
                var (atomId, _) = FunctorTable.Lookup(fid);
                if (AtomTable.GetById(atomId)?.Name is { } name) (names ??= new HashSet<string>()).Add(name);
            }
        }
        if (names is null) return (null, null, null);
        List<Clause>? statics = null;
        var pending = new Stack<Term>();
        for (int i = 0; i < firstAdded; i++)
        {
            var c = manifest.Clauses[i];
            if (c.Kind is ClauseKind.Directive or ClauseKind.Fact || IsDynamicHead(module, c)) continue;
            if (CallsAny(c.Term, names, pending)) (statics ??= new List<Clause>()).Add(c);
        }
        return (statics, DynamicCallersIn(module, names, pending), names);
    }

    /// <summary>The dynamic predicates whose rules compile in
    /// <paramref name="module"/> and name one of <paramref name="names"/>.</summary>
    private List<int>? DynamicCallersIn(string module, HashSet<string> names, Stack<Term> pending)
    {
        List<int>? dynamics = null;
        foreach (var (fid, clauses) in E._dynStore.Slots)
        {
            if (clauses.Count == 0 || E._dynStore.HoldsOnlyFacts(fid) || E.DynamicContextModule(fid) != module)
                continue;
            foreach (var c in clauses)
                if (c.Kind != ClauseKind.Fact && CallsAny(c.Term, names, pending))
                {
                    (dynamics ??= new List<int>()).Add(fid);
                    break;
                }
        }
        return dynamics;
    }

    /// <summary>What a load changes in the code that calls a name: the
    /// callers <see cref="ShadowedCallers"/> finds, linked again in the running
    /// query, and their compiled code evicted. Shared by a consult and by an
    /// import into <c>user</c> made after the load that defined it.</summary>
    private sealed class ShadowRelink
    {
        private readonly ConsultPipeline _pipeline;
        private Dictionary<string, List<Clause>>? _callers;
        private List<int>? _dynamics;
        private Dictionary<string, HashSet<string>>? _changedNames;

        public ShadowRelink(ConsultPipeline pipeline) => _pipeline = pipeline;

        /// <summary>Whether it compiles no view of a dynamic predicate again:
        /// what else it changes is in the links it publishes, and in the code
        /// running at the load, which the next query does not run.</summary>
        public bool KeepsDynamicViews => _dynamics is null;

        private PrologEngine E => _pipeline.E;

        public void Add(string module, int firstAdded, HashSet<int>? had, List<int>? imported,
            HashSet<int>? withdrawn)
        {
            var (statics, dynamics, names) = _pipeline.ShadowedCallers(module, firstAdded, had, imported, withdrawn);
            if (names is not null)
            {
                _changedNames ??= new Dictionary<string, HashSet<string>>();
                if (_changedNames.TryGetValue(module, out var known)) known.UnionWith(names);
                else _changedNames[module] = names;
            }
            if (statics is not null)
            {
                _callers ??= new Dictionary<string, List<Clause>>();
                if (!_callers.TryGetValue(module, out var callers)) _callers[module] = statics;
                else
                    foreach (var c in statics)
                        if (!callers.Contains(c)) callers.Add(c);
            }
            if (dynamics is not null)
                foreach (int fid in dynamics)
                    if (!(_dynamics ??= new List<int>()).Contains(fid)) _dynamics.Add(fid);
        }

        /// <summary>ADR-015 (clause selection amendment): the predicates of
        /// <paramref name="module"/> whose code holds a copy of a wrapper whose
        /// clauses the load changed (<paramref name="added"/> defines it, or
        /// <paramref name="changed"/> names it), linked again from their
        /// clauses, their compiled code gone. The wrapper is no changed name:
        /// a frame running such a copy at the load goes on with it.</summary>
        public void AddUnfoldedCallers(string module, IReadOnlyList<Clause>? added,
            IEnumerable<int>? changed)
        {
            if (E.UnfoldedCallersOf(module) is not { Count: > 0 } record
                || !E._modules.TryGetValue(module, out var manifest))
                return;
            HashSet<int>? callerFids = null;
            void Changed(int fid)
            {
                if (record.TryGetValue(fid, out var callers) && callers.Count > 0)
                    (callerFids ??= new HashSet<int>()).UnionWith(callers);
            }
            if (added is not null)
                foreach (var c in added)
                    if (c.Kind != ClauseKind.Directive) Changed(HeadFunctorIdOf(c));
            if (changed is not null)
                foreach (int fid in changed) Changed(fid);
            if (callerFids is null) return;
            var statics = new List<Clause>();
            var heads = E.HeadsOf(manifest);
            foreach (int fid in callerFids) heads.AppendClausesOf(fid, statics);
            AddCallers(module, statics);
        }

        /// <summary>ADR-015 (clause selection amendment): the code that calls a
        /// meta-predicate whose template the load changed (ADR-056: the
        /// template says which arguments take the caller's module), in the
        /// modules whose last rewrite asked for it, the clauses of
        /// <paramref name="loaded"/> from <paramref name="firstAdded"/> aside.
        /// Not changed names: a frame running such a caller at the load goes
        /// on with its code.</summary>
        public void AddMetaPredicateCallers(HashSet<int> changed, string loaded, int firstAdded)
        {
            HashSet<string>? names = null;
            foreach (int fid in changed)
                if (AtomTable.GetById(FunctorTable.Lookup(fid).Item1)?.Name is { } name)
                    (names ??= new HashSet<string>()).Add(name);
            if (names is null) return;
            var pending = new Stack<Term>();
            foreach (var (module, manifest) in E._modules)
            {
                // The load's own clauses link with the new templates.
                int end = module == loaded ? Math.Min(firstAdded, manifest.Clauses.Count) : manifest.Clauses.Count;
                if ((end == 0 && module == loaded) || !E.MayCallMetaPredicate(module, changed)) continue;
                E.MetaCallerScans++;
                var statics = new List<Clause>();
                for (int i = 0; i < end; i++)
                {
                    var c = manifest.Clauses[i];
                    if (c.Kind is ClauseKind.Directive or ClauseKind.Fact || _pipeline.IsDynamicHead(module, c)) continue;
                    if (CallsAny(c.Term, names, pending)) statics.Add(c);
                }
                AddCallers(module, statics);
                if (_pipeline.DynamicCallersIn(module, names, pending) is { } dynamics)
                    foreach (int fid in dynamics)
                        if (!(_dynamics ??= new List<int>()).Contains(fid)) _dynamics.Add(fid);
            }
        }

        private void AddCallers(string module, List<Clause> statics)
        {
            if (statics.Count == 0) return;
            _callers ??= new Dictionary<string, List<Clause>>();
            if (!_callers.TryGetValue(module, out var known)) _callers[module] = statics;
            else
                foreach (var c in statics)
                    if (!known.Contains(c)) known.Add(c);
        }

        /// <summary>ADR-038 (fifth amendment): text without module/2 calls what
        /// user imports, where it neither defines nor imports the name itself.
        /// A call that had nothing behind it reaches the import by its bare
        /// name; one that reached another predicate is linked again.</summary>
        public void AddUserImportsElsewhere(List<int> imported, HashSet<int>? reimports)
        {
            foreach (var (name, m) in E._modules)
            {
                if (!E.SeesUserImports(name)) continue;
                List<int>? changed = null;
                foreach (int fid in imported)
                    if (!m.Imports.ContainsKey(fid)
                        && (reimports is not null && reimports.Contains(fid) || E.ResolvesGlobally(name, fid)))
                        (changed ??= new List<int>()).Add(fid);
                if (changed is not null) Add(name, m.Clauses.Count, null, changed, null);
            }
        }

        /// <summary>Names imported into user after its code was read.</summary>
        public void AddImportsIntoUser(List<int> imported)
        {
            if (E._modules.TryGetValue(PrologEngine.DefaultModuleName, out var user))
                Add(PrologEngine.DefaultModuleName, user.Clauses.Count, null, imported, null);
            AddUserImportsElsewhere(imported, reimports: null);
        }

        /// <summary>Links the callers again in the running query (and the
        /// suspended ones that share its code), compiles the dynamic views
        /// again from the store, and patches the code running at the load
        /// (ADR-015). The first reason the running code cannot follow, or
        /// null.</summary>
        public string? LinkLive(Activation liveEng)
        {
            string? error = null;
            if (_callers is not null)
                foreach (var (target, callers) in _callers)
                {
                    E.LinkConsultedStaticPredicatesLive(liveEng, callers, target);
                    if (E.OtherLiveEnginesByTable(liveEng) is { } others)
                        foreach (var other in others)
                            E.LinkConsultedStaticPredicatesLive(other, callers, target);
                }
            // A dynamic predicate's view is compiled again from the store, its
            // rules in the module's context as it is now.
            if (_dynamics is not null)
                foreach (int fid in _dynamics)
                {
                    error ??= E.RebuildDynamicViewRunning(liveEng, fid, _changedNames);
                    if (E.OtherLiveEnginesByTable(liveEng) is { } others)
                        foreach (var other in others)
                            error ??= E.RebuildDynamicViewRunning(other, fid, _changedNames);
                }
            // The code running at the load, the goal's body and the versions
            // the load replaced, calls what the program calls now.
            if (_changedNames is not null)
            {
                error ??= E.PatchRunningCode(liveEng, _changedNames);
                if (E.OtherLiveEnginesByTable(liveEng) is { } others)
                    foreach (var other in others)
                        error ??= E.PatchRunningCode(other, _changedNames);
            }
            return error;
        }

        /// <summary>The callers' compiled code goes; a dynamic one's as after
        /// a mutation.</summary>
        public void Evict(Action<string, int> evict)
        {
            if (_callers is not null)
                foreach (var (target, callers) in _callers)
                    foreach (var c in callers) evict(target, HeadFunctorIdOf(c));
            if (_dynamics is not null)
                foreach (int fid in _dynamics) E.InvalidateDynamicCache(fid, load: true);
        }
    }

    // Under the bare name and the module's own: a caller compiled in the
    // module looked it up by the one, an importer by the other.
    private void EvictLoaded(HashSet<int> changedHeads, string module, int bare)
    {
        E.ForgetCurrentLocals(module);
        foreach (int fid in new[] { bare, PrologEngine.MangleFunctor(module, bare) })
            if (changedHeads.Add(fid))
            {
                E.InvalidateIlForFunctor(fid, load: true);
                // And the code that copied the old clauses in: a region it
                // is a member of, a caller that inlined it.
                E.IlPromotion.StaticClausesChanged(fid);
            }
    }

    /// <summary>The running query's views hold what the load did: the
    /// evicted heads, and the choice points of the compiled code the eviction
    /// retired, which continue on Tier-0 at their alternatives (ADR-049,
    /// point 14). Code running at the load that the program as it is now
    /// does not compile to the same calls raises: the patch does not
    /// guess.</summary>
    private void FinishLiveRelink(HashSet<int> changedHeads, string? runningCodeError)
    {
        if (E._liveConsultEngine is not { } liveView) return;
        E.NoteViewRelinked(liveView, changedHeads);
        if (E.OtherLiveEnginesByTable(liveView) is { } others)
            foreach (var other in others) E.NoteViewRelinked(other, changedHeads);
        runningCodeError ??= E.RetargetRetiredChoicePoints(liveView);
        if (E.OtherLiveEnginesByTable(liveView) is { } cpOthers)
            foreach (var other in cpOthers) runningCodeError ??= E.RetargetRetiredChoicePoints(other);
        if (runningCodeError is not null)
            throw new ShumwayPrologException(IsoError.SystemError(runningCodeError, liveView));
    }

    /// <summary>ADR-015, ADR-038 (fifth amendment): names a goal or the host
    /// imported into <c>user</c> after the load that defined them, linked as
    /// a file of <c>user</c> with the directive links them: the code of
    /// <c>user</c> and of the modules without <c>:- module/2</c> that names
    /// one, and the code running at the import.</summary>
    internal void RelinkImportsIntoUser(List<int> imported)
    {
        var shadow = new ShadowRelink(this);
        shadow.AddImportsIntoUser(imported);
        string? runningCodeError = null;
        if (E._liveConsultEngine is { } live)
        {
            E.RefreshImportMapLive(live);
            if (E.OtherLiveEnginesByTable(live) is { } importers)
                foreach (var other in importers) E.RefreshImportMapLive(other);
            runningCodeError = shadow.LinkLive(live);
        }
        var changedHeads = new HashSet<int>();
        foreach (int fid in imported) EvictLoaded(changedHeads, PrologEngine.DefaultModuleName, fid);
        shadow.Evict((module, bare) => EvictLoaded(changedHeads, module, bare));
        FinishLiveRelink(changedHeads, runningCodeError);
    }

    private bool IsDynamicHead(string module, Clause c)
    {
        int fid = HeadFunctorIdOf(c);
        return E._dynStore.IsDynamic(fid) || E._dynStore.IsDynamic(PrologEngine.MangleFunctor(module, fid));
    }

    // Whether term holds an atom or a compound named in names.
    private static bool CallsAny(Term term, HashSet<string> names, Stack<Term> pending)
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

    /// <summary>Removes the clauses other sources gave <paramref name="target"/>
    /// for the predicates <paramref name="ownDefinitions"/> names: the
    /// target's own source now defines them, and redefines them.</summary>
    private void DropForeignDefinitions(ModuleManifest target, HashSet<int> ownDefinitions,
        string ownSource)
    {
        var warned = new HashSet<int>();
        for (int i = E._foreignClauses.Count - 1; i >= 0; i--)
        {
            var (src, tgt, c) = E._foreignClauses[i];
            if (tgt != target.Name || src == ownSource) continue;
            int fid = HeadFunctorIdOf(c);
            if (!ownDefinitions.Contains(fid)) continue;
            target.Clauses.Remove(c);
            E.StaticClausesEdited(target);
            E._foreignClauses.RemoveAt(i);
            if (warned.Add(fid)) WarnRedefined(target.Name, fid, ownSource, src);
        }
    }

    // An if a text leaves open would drop what follows, in silence.
    private void WarnIfLeftOpen(string file, int open)
        => E.Warn($"warning: {System.IO.Path.GetFileName(file)}: ends with "
            + (open == 1 ? "an ':- if'" : $"{open} ':- if'") + " that no ':- endif' closes; closed at its end");

    private string WhereIs(string? includedFile, SourcePosition position)
    {
        string? file = includedFile ?? E._currentLoadFile;
        return (file is null ? "line " : System.IO.Path.GetFileName(file) + ":") + position.Line;
    }

    private void WarnRedefined(string module, int fid, string bySource, string previousSource)
    {
        var (atomId, arity) = FunctorTable.Lookup(fid);
        string name = AtomTable.GetById(atomId)?.Name ?? "?";
        // ADR-077: the clauses of a tabled predicate are named by the predicate.
        if (name.StartsWith(GeneratedNames.TableBase, StringComparison.Ordinal))
            name = name.Substring(GeneratedNames.TableBase.Length);
        E.Warn($"warning: {module}:{name}/{arity} redefined by {DescribeSource(bySource)}; "
            + $"the clauses from {DescribeSource(previousSource)} are replaced");
    }

    private static string DescribeSource(string sourceKey)
        => sourceKey.StartsWith("module:", StringComparison.Ordinal)
            ? "module " + sourceKey.Substring("module:".Length)
            : sourceKey.Length > "file:".Length
                ? System.IO.Path.GetFileName(sourceKey.Substring("file:".Length))
                : "a consulted text";

    /// <summary>A clause with a module-qualified head <c>M:Head</c> (a bound atom
    /// <c>M</c>) defines <c>Head</c> in module <c>M</c> — e.g. atts.pl's
    /// <c>user:term_expansion(...)</c>. Returns the module name and the clause with
    /// the <c>M:</c> stripped from its head; <c>false</c> for an ordinary clause.</summary>
    // A clause head `M:term_expansion(_,_)` or `M:goal_expansion(_,_)`: atts.pl
    // and dcgs.pl install `user:term_expansion/2` and `user:goal_expansion/2` to
    // register the global expansion hooks. We strip the `M:` and keep the clause
    // in the consulting
    // file's module. The hook functor is pinned global (IsGlobalHookFunctor), so it
    // still installs the single global hook; but its body resolves against the file
    // module's own predicates (dcgs' `dcg_rule`, atts' `expand_terms`) — routing the
    // whole clause into module M instead would leave those body calls unresolved.
    // Any other `M:Head` defines Head in M (ADR-055, TrySplitForeignHead).
    private static bool TryStripHookHead(Clause clause, out Clause stripped)
    {
        stripped = clause;
        Term term = clause.Term;
        if (term is CompoundTerm { Functor: ":-", Args: [var head, var body] })
        {
            if (head is CompoundTerm { Functor: ":", Args: [AtomTerm, var h0] } && IsHookHead(h0))
            {
                stripped = new Clause(clause.Kind,
                    new CompoundTerm(":-", new[] { h0, body }) { Position = term.Position },
                    clause.Position);
                return true;
            }
            return false;
        }
        if (term is CompoundTerm { Functor: ":", Args: [AtomTerm, var h1] } && IsHookHead(h1))
        {
            stripped = Clause.From(h1);
            return true;
        }
        return false;
    }

    private static bool IsHookHead(Term head) =>
        head is CompoundTerm c
        && ((c.Functor == "term_expansion" && c.Args.Length is 2 or 6)
            || (c.Functor == "goal_expansion" && c.Args.Length == 2));

    /// <summary>A <c>:- dynamic</c> or <c>:- multifile</c> declaration of an
    /// expansion hook. While nothing defines the hook it becomes an empty
    /// dynamic predicate, like any multifile one: current, a call fails, and
    /// asserts go to it. Hook clauses from a source still take the static
    /// pipeline, and the declaration gives way to them (IsDeclaredOnlyHook at
    /// the clause routing).</summary>
    private void DeclareHook(int fid)
    {
        if (E.HasPredicate(fid)) return;
        E._dynStore.MarkDynamic(fid);
        if (!E._dynStore.HasClauses(fid))
            E._dynStore[fid] = new ClauseList();
    }

    /// <summary>ADR-040 (Arity amendment): a predicate the text
    /// defines that the global module does not know yet is dynamic, as if
    /// the text declared it, so assert, retract and abolish work on it. A
    /// name the engine knows keeps what it is: a builtin, a static
    /// predicate (a global dynamic would take over a legacy module's), or
    /// one already dynamic.</summary>
    private void DeclareDatabasePredicates(List<Clause> clauses, HashSet<int>? tabled)
    {
        foreach (var c in clauses)
        {
            if (c.Kind == ClauseKind.Directive) continue;
            int fid = HeadFunctorIdOf(c);
            // Tabling transforms static clauses. An expansion hook marked here
            // goes back to its static pipeline at routing (IsDeclaredOnlyHook).
            if (tabled?.Contains(fid) == true || E.HasGlobalPredicate(fid))
                continue;
            E._dynStore.MarkDynamic(fid);
        }
    }

    /// <summary>Early-activation clause surgery: a <c>term_expansion/2</c>
    /// clause is renamed to <paramref name="earlyName"/> (so only the directive
    /// probe consults it); a <c>goal_expansion/2</c> or <c>term_expansion/6</c>
    /// clause is dropped (<paramref name="dropClause"/>) — a partial hook must
    /// never reach the global aggregate. Returns false for ordinary clauses
    /// (helpers), which the hidden module keeps verbatim.</summary>
    private static bool TryRenameEarlyHookClause(
        Clause c, string earlyName, out Clause renamed, out bool dropClause)
    {
        renamed = c;
        dropClause = false;
        (Term head, Term? body) = c.Term is CompoundTerm { Functor: ":-", Args: [var h, var b] }
            ? (h, b) : (c.Term, null);
        if (head is not CompoundTerm hc || !IsHookHead(head)) return false;
        if (hc.Functor != "term_expansion" || hc.Args.Length != 2)
        {
            dropClause = true;
            return true;
        }
        Term newHead = new CompoundTerm(earlyName, hc.Args) { Position = hc.Position };
        Term newTerm = body is null
            ? newHead
            : new CompoundTerm(":-", new[] { newHead, body }) { Position = c.Term.Position };
        renamed = new Clause(c.Kind, newTerm, c.Position);
        return true;
    }

    // A collected (M:-stripped) clause defining a term_expansion / goal_expansion
    // hook — its head is one of those functors.
    internal static bool IsHookClauseHead(Clause c)
    {
        Term head = c.Kind == ClauseKind.Rule
            && c.Term is CompoundTerm { Functor: ":-", Args: [var h, _] }
            ? h : c.Term;
        return IsHookHead(head);
    }

    // Applies goal_expansion to the `{ Goal }` braces of a DCG rule, leaving the
    // grammar structure (nonterminals, terminal lists, pushbacks) untouched.
    // Descends the DCG control constructs only; anything else is grammar-speak.
    private Clause ExpandDcgBraceGoals(Clause c)
    {
        if (c.Term is not CompoundTerm { Functor: "-->", Args: [var head, var body] } rule)
            return c;
        Term newBody = WalkDcgBody(body);
        return ReferenceEquals(newBody, body)
            ? c
            : new Clause(c.Kind,
                new CompoundTerm("-->", new[] { head, newBody }) { Position = rule.Position },
                c.Position);
    }

    private Term WalkDcgBody(Term b)
    {
        switch (b)
        {
            case CompoundTerm { Functor: "," or ";" or "->" or "*->" or "|", Args.Length: 2 } c2:
            {
                Term a0 = WalkDcgBody(c2.Args[0]);
                Term a1 = WalkDcgBody(c2.Args[1]);
                return ReferenceEquals(a0, c2.Args[0]) && ReferenceEquals(a1, c2.Args[1])
                    ? b
                    : new CompoundTerm(c2.Functor, new[] { a0, a1 }) { Position = c2.Position };
            }
            case CompoundTerm { Functor: "\\+", Args.Length: 1 } n1:
            {
                Term a0 = WalkDcgBody(n1.Args[0]);
                return ReferenceEquals(a0, n1.Args[0])
                    ? b
                    : new CompoundTerm("\\+", new[] { a0 }) { Position = n1.Position };
            }
            case CompoundTerm { Functor: "{}", Args.Length: 1 } br:
            {
                Term g = E.ExpandGoalTreeIn(br.Args[0]);
                return ReferenceEquals(g, br.Args[0])
                    ? b
                    : new CompoundTerm("{}", new[] { g }) { Position = br.Position };
            }
            default:
                return b;   // nonterminal / terminal list / var — grammar, not goals
        }
    }

    // Wraps an in-file hook clause's body with the order guard '$te_after'(index),
    // so the re-expansion pass fires it only for clauses after position `index`
    // (its own definition). Inert for every later consult (pos = -1).
    private static Clause GuardHookClause(Clause c, int index)
    {
        Term guard = new CompoundTerm("$te_after", new Term[] { new IntTerm(index) });
        if (c.Kind == ClauseKind.Rule
            && c.Term is CompoundTerm { Functor: ":-", Args: [var head, var body] } rule)
        {
            Term newBody = new CompoundTerm(",", new[] { guard, body });
            return new Clause(c.Kind,
                new CompoundTerm(":-", new[] { head, newBody }) { Position = rule.Position },
                c.Position);
        }
        // A fact hook (term_expansion(a, b).) becomes a rule guarded by the goal.
        return new Clause(ClauseKind.Rule,
            new CompoundTerm(":-", new[] { c.Term, guard }) { Position = c.Term.Position },
            c.Position);
    }

    // The in-file re-expansion pass: re-applies term_expansion / goal_expansion to
    // this consult's committed clauses (the slice [baseOffset, baseOffset+count) of
    // the module's clause list), now that the file's own hooks are live. Each hook
    // is order-guarded, so it fires only for clauses after its definition. The hook
    // compiles once (first QueryAll) and is dispatched per clause — no per-clause
    // recompile. Only rebuilds + invalidates when something actually expanded.
    // Clauses this consult routed into the dynamic store, for the re-expansion
    // pass: (functor, index in its store slot, position in the kept-clause
    // numbering the '$te_after' hook guards use). Null when none.
    private List<(int Fid, int SlotIdx, int Pos)>? _dynRoutedThisConsult;

    /// <summary>Stores a clause term_expansion produced for a dynamic predicate
    /// at its source position <paramref name="local"/> of this consult: after
    /// the clauses the main loop stored from lines before it, before those
    /// from lines after it. Returns false for any other clause.</summary>
    private bool TryStoreProducedDynamic(Clause produced, int local, string moduleName,
        HashSet<int>? pendingMultifile, Func<ModuleRewrite.Context> multifileCtx)
    {
        Clause routed = produced;
        // A grammar rule is routed by its translated head, as in the main loop.
        if (routed.Kind == ClauseKind.DcgRule)
        {
            var dcgT = Shumway.Compiler.Parsing.DcgTransform.Apply(
                new[] { routed }, failFast: !E._flags.DebugCodegen);
            if (dcgT.Count == 1 && dcgT[0].Kind != ClauseKind.DcgRule) routed = dcgT[0];
        }
        if (!PrologEngine.TryExtractHead(routed, out string n, out int a)) return false;
        int bare = FunctorTable.Intern(AtomTable.Intern(n, permanent: true).Id, a);
        // The store key, as the main loop computes it: the module's own name
        // when it owns its dynamics (the manifest is committed by now).
        bool owns = E.ModuleOwnsDynamics(moduleName) && !PrologEngine.IsGlobalHookFunctor(bare);
        int fid = owns ? PrologEngine.MangleFunctor(moduleName, bare) : bare;
        if (!E._dynStore.IsDynamic(fid)) return false;
        // The first clause the main loop stored from a later line marks the
        // place; the ones after it move up by one.
        int insertAt = -1;
        if (_dynRoutedThisConsult is { } routedList)
            foreach (var (rf, slotIdx, pos) in routedList)
                if (rf == fid && pos > local && (insertAt < 0 || slotIdx < insertAt))
                    insertAt = slotIdx;
        bool isMultifile = pendingMultifile?.Contains(bare) == true;
        int at = StoreDynamicClause(routed, fid, moduleName, isMultifile, multifileCtx, insertAt,
            ownsDynamics: owns);
        if (insertAt >= 0 && _dynRoutedThisConsult is { } shifted)
            for (int i = 0; i < shifted.Count; i++)
            {
                var (rf, slotIdx, pos) = shifted[i];
                if (rf == fid && slotIdx >= at) shifted[i] = (rf, slotIdx + 1, pos);
            }
        return true;
    }

    /// <summary>The indicators of a <c>dynamic</c> or <c>multifile</c>
    /// directive with the module each one is qualified with, or null for a
    /// bare one: a single indicator, a list or a conjunction of them, under
    /// an <c>as</c> decoration or not. <c>:- dynamic(user:dq/1)</c> in a
    /// module declares the global module's predicate (ADR-038, amendment).</summary>
    private static List<(string? Module, string Name, int Arity)> ReadQualifiedSpecs(
        Term arg, string directive)
    {
        var result = new List<(string?, string, int)>();
        var pending = new Stack<Term>();
        pending.Push(arg);
        while (pending.Count > 0)
        {
            Term t = pending.Pop();
            while (t is CompoundTerm { Functor: "as", Args: [var decorated, _] }) t = decorated;
            if (t is CompoundTerm { Functor: ",", Args: [var left, var right] })
            {
                pending.Push(right);
                pending.Push(left);
                continue;
            }
            if (t is CompoundTerm { Functor: ".", Args: [var head, var tail] })
            {
                pending.Push(tail);
                pending.Push(head);
                continue;
            }
            if (t is AtomTerm { Name: "[]" }) continue;
            string? module = t switch
            {
                CompoundTerm { Functor: ":", Args: [AtomTerm m, CompoundTerm { Functor: "/", Args.Length: 2 }] } => m.Name,
                CompoundTerm { Functor: "/", Args: [CompoundTerm { Functor: ":", Args: [AtomTerm m2, _] }, _] } => m2.Name,
                _ => null,
            };
            if (!TryReadFunctorSpec(t, out var spec))
                throw new InvalidOperationException(
                    $"Malformed :- {directive} directive (expected Name/Arity, a list of them, "
                    + "or a comma-separated sequence).");
            result.Add((module, spec.Name, spec.Arity));
        }
        return result;
    }

    /// <summary>A clause of a dynamic predicate enters the dynamic store, where
    /// assert, retract and clause/2 all find it, whichever way the consult met
    /// it: read from the source, or produced by term_expansion. At the end of
    /// the slot, or at <paramref name="insertAt"/> when that is not -1.
    /// Returns the position it landed at.</summary>
    private int StoreDynamicClause(Clause c, int fid, string moduleName, bool isMultifile,
        Func<ModuleRewrite.Context> multifileCtx, int insertAt, bool ownsDynamics = false,
        bool foreign = false)
    {
        // A predicate of a module that owns its dynamics compiles every clause
        // in the module's context at query setup, so none is rewritten here.
        if (isMultifile && moduleName != PrologEngine.DefaultModuleName && !ownsDynamics)
            c = ModuleRewrite.Rewrite(c, multifileCtx());
        // §7.6.2: a source-declared clause for a dynamic predicate enters the
        // database in its converted form, exactly as an assertz'd one does.
        c = Shumway.Compiler.Ast.ClauseBodyConversion.Convert(c);
        // After the clauses attached libraries hold for it (ADR-075).
        E.InstallPendingClauses(E._liveConsultEngine, fid);
        int at;
        if (insertAt < 0)
        {
            E._dynStore.AppendClause(fid, c);
            at = E._dynStore[fid].Count - 1;
        }
        else
        {
            E._dynStore.InsertClauseAt(fid, insertAt, c);
            at = insertAt;
        }
        // ADR-023: a CONSULT-borne clause is a mutation of the dynamic
        // predicate exactly like a runtime assertz, and must invalidate the
        // same things: the promoted snapshot, every live interpreter's
        // IlByFunctorId slot, the caller-inlined-snapshot staleness set, the
        // caches. Without this, Logtalk's '$lgt_current_object_'/11, whose
        // registrations are consulted generated facts, kept serving a
        // pre-consult snapshot under promotion.
        E.InvalidateDynamicCache(fid);
        // ADR-023 priming: a `:- dynamic`/`:- visible` predicate declared with
        // source clauses runs as its snapshot from the first call.
        E.IlPromotion.MarkPrime(fid);
        // A clause from a named module is rewritten under that module's
        // context at query setup, so its body calls to module-locals mangle as
        // the module's static clauses do. A multifile clause is already
        // rewritten above and gets no seed module: a later contributor from
        // another module would hijack the context.
        if (moduleName != PrologEngine.DefaultModuleName && !isMultifile)
            E._dynamicSeedModule[fid] = moduleName;
        // What this source gave another module's dynamic predicate (ADR-055
        // point 6) is withdrawn when the source is loaded again, as a
        // multifile contribution is; the module's own clauses stay.
        if ((isMultifile || foreign) && _multifileSource is { } source)
        {
            if (!E._multifileClauses.TryGetValue(source, out var given))
                E._multifileClauses[source] = given = new List<(int, Clause)>();
            given.Add((fid, c));
        }
        return at;
    }

    /// <summary>A stored clause of this consult replaced by its expansion: the
    /// record of what the source gave a multifile predicate follows it.</summary>
    private void NoteMultifileReplaced(int fid, Clause old, Clause replacement)
    {
        if (_multifileSource is null
            || !E._multifileClauses.TryGetValue(_multifileSource, out var given)) return;
        for (int i = given.Count - 1; i >= 0; i--)
            if (ReferenceEquals(given[i].Clause, old))
            {
                given[i] = (fid, replacement);
                return;
            }
    }

    /// <summary>A reload takes back what its source gave multifile predicates
    /// the last time, and only that: the clauses other sources gave and the
    /// asserted ones stay, and the reloaded clauses land after them. Inside a
    /// query through retract's path, so the rest of the query stops seeing
    /// them too.</summary>
    private void WithdrawMultifileClauses(string? source)
    {
        if (source is null || !E._multifileClauses.TryGetValue(source, out var given)) return;
        E._multifileClauses.Remove(source);
        foreach (var (fid, c) in given)
        {
            if (E._liveConsultEngine is { } live) E.RemoveDynamicByReference(live, fid, c);
            else E.RemoveDynamicClause(fid, c);
        }
    }

    /// <summary>Answers the heads of the static predicates whose clauses the
    /// pass replaced, added or took, or null when it changed none.</summary>
    private HashSet<int>? ReExpandInFileHooks(ModuleManifest manifest, int baseOffset, int count,
        HashSet<int>? pendingDiscontiguous, int firstHookIndex, bool inFileGoalHooks,
        string moduleName, HashSet<int>? pendingMultifile,
        Func<ModuleRewrite.Context> multifileCtx)
    {
        long profT0 = PrologEngine.LoadProfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        try
        {
            return ReExpandInFileHooksCore(manifest, baseOffset, count, pendingDiscontiguous,
                firstHookIndex, inFileGoalHooks, moduleName, pendingMultifile, multifileCtx);
        }
        finally
        {
            if (PrologEngine.LoadProfEnabled)
            {
                PrologEngine.ProfReExpandTicks +=
                    System.Diagnostics.Stopwatch.GetTimestamp() - profT0;
                PrologEngine.ProfReExpandCalls++;
            }
        }
    }

    private HashSet<int>? ReExpandInFileHooksCore(ModuleManifest manifest, int baseOffset, int count,
        HashSet<int>? pendingDiscontiguous, int firstHookIndex, bool inFileGoalHooks,
        string moduleName, HashSet<int>? pendingMultifile,
        Func<ModuleRewrite.Context> multifileCtx)
    {
        HashSet<int>? rewrittenHeads = null;
        void Rewritten(Clause clause)
        {
            if (clause.Kind != ClauseKind.Directive)
                (rewrittenHeads ??= new HashSet<int>()).Add(HeadFunctorIdOf(clause));
        }
        bool hasTermExp = E.HasTermExpansions || E.HasPrologTermExpansion
            || E.HasPrologTermExpansion6;
        // Re-applying goal_expansion is only needed when this file defined
        // goal_expansion clauses: for a pass-through clause the main loop
        // already applied every hook that was live then, and no new goal hook
        // means the re-apply is a no-op by construction — skip its QueryAlls.
        bool hasGoalExp = inFileGoalHooks
            && (E.HasGoalExpansions || E.HasPrologGoalExpansion);
        if (!hasTermExp && !hasGoalExp) return null;

        var rebuilt = new List<Clause>(count);
        bool changed = false;
        try
        {
            for (int local = 0; local < count; local++)
            {
                Clause c = manifest.Clauses[baseOffset + local];
                // A clause at or before the first in-file hook cannot be
                // affected: every in-file hook is order-guarded to fire only
                // for clauses after its own position.
                if (local <= firstHookIndex)
                {
                    rebuilt.Add(c);
                    continue;
                }
                if (c.Kind == ClauseKind.DcgRule)
                {
                    // `-->` itself is core (DcgTransform) — no term_expansion.
                    // But the rule's `{ Goal }` braces hold plain goals that the
                    // in-file goal_expansion must rewrite (clpz's DCG bodies are
                    // full of `{ A cis_leq B }` macro goals); the grammar part
                    // (nonterminals, terminal lists) stays opaque.
                    if (hasGoalExp)
                    {
                        E._consultExpandPos = local;
                        Clause dcgGe = ExpandDcgBraceGoals(c);
                        if (!ReferenceEquals(dcgGe, c))
                        {
                            changed = true;
                            Rewritten(c);
                        }
                        rebuilt.Add(dcgGe);
                    }
                    else rebuilt.Add(c);
                    continue;
                }
                E._consultExpandPos = local;
                if (hasTermExp && E.TryPrologTermExpansion(c.Term, out var pexp))
                {
                    // Newly expanded content — goal_expansion applies to it (as in
                    // the main loop). Its own goals have not been expanded yet.
                    changed = true;
                    Rewritten(c);
                    foreach (var t in pexp)
                    {
                        var produced = hasGoalExp ? E.ExpandClauseGoals(Clause.From(t)) : Clause.From(t);
                        // A clause of a dynamic predicate goes where the main
                        // loop sends one read from the source: the dynamic
                        // store, at the place its source line held. Kept here,
                        // retract/1 and a qualified clause/2 never saw it.
                        if (TryStoreProducedDynamic(produced, local, moduleName,
                                pendingMultifile, multifileCtx))
                            continue;
                        Rewritten(produced);
                        rebuilt.Add(produced);
                    }
                }
                else if (hasGoalExp)
                {
                    // Passed through term_expansion unchanged. Re-apply
                    // goal_expansion: during a file's first consult its own
                    // goal_expansion/2 hooks were not live in the main loop
                    // (clauses commit at consult end), so a body using an in-file
                    // hook — clpz's `cis_leq`/`cis`/`get_attr` goal-expansion
                    // macros — was left unexpanded there. goal_expansion is
                    // idempotent at its fixpoint (a rewritten goal no longer
                    // matches the hook that produced it: put_atts/3 -> M:put_atts,
                    // cis_leq -> cis_geq), so re-applying a clause the main loop
                    // already expanded (a pre-live hook) is a no-op.
                    Clause ge = E.ExpandClauseGoals(c);
                    if (!ReferenceEquals(ge, c))
                    {
                        changed = true;
                        Rewritten(c);
                    }
                    rebuilt.Add(ge);
                }
                else
                {
                    rebuilt.Add(c);
                }
            }
        }
        finally { E._consultExpandPos = -1; }

        // Dynamic-routed clauses see the in-file goal_expansion hooks too — the
        // same load-time semantics their static neighbours get (SWI/Trealla
        // store the expanded body; the split routing must not change that).
        // goal_expansion only: it is shape-preserving, so the store slot is
        // replaced in place. (term_expansion on a dynamic-predicate clause can
        // fan out to several clauses and is not re-applied here.)
        if (hasGoalExp && _dynRoutedThisConsult is { } dynRouted)
        {
            try
            {
                foreach (var (fid, slotIdx, pos) in dynRouted)
                {
                    if (pos <= firstHookIndex) continue;
                    var slot = E._dynStore.Slot(fid);
                    if (slotIdx >= slot.Count) continue;
                    E._consultExpandPos = pos;
                    Clause ge = E.ExpandClauseGoals(slot[slotIdx]);
                    if (ReferenceEquals(ge, slot[slotIdx])) continue;
                    // A hook can leave a non-goal (a number, a naked var) in a
                    // control position — the stored form stays converted.
                    Clause stored = Shumway.Compiler.Ast.ClauseBodyConversion.Convert(ge);
                    NoteMultifileReplaced(fid, slot[slotIdx], stored);
                    E._dynStore.ReplaceClauseAt(fid, slotIdx, stored);
                    E.InvalidateDynamicCache(fid);
                }
            }
            finally { E._consultExpandPos = -1; }
        }
        _dynRoutedThisConsult = null;

        // Contiguity was deferred (unexpanded grammar clauses shared one head);
        // check it now on the expanded clauses.
        ValidateContiguity(rebuilt, pendingDiscontiguous, pendingMultifile);

        if (changed)
        {
            manifest.Clauses.RemoveRange(baseOffset, count);
            manifest.Clauses.InsertRange(baseOffset, rebuilt);
            E.StaticClausesEdited(manifest);
        }
        // The re-expansion ran queries mid-consult, which compiled + cached the
        // program against the (possibly still-crude, or now-expanded) manifest.
        // The per-module transform cache detects the in-place clause
        // replacements (element-wise reference snapshot) at the next product
        // build and drops exactly the changed modules' compiled predicates —
        // no wholesale static-cache clear needed. The merged view and the
        // static link do describe the superseded program, so they drop.
        E._skipCompileMergedCache = null;
        E._staticLink = null;
        E.DropStaticClauseCaches();
        E._hookIndexValid = false;   // hook discriminator index reads the same clauses
        E.InvalidatePersistent();
        return rewrittenHeads;
    }

    /// <summary>ADR-035 — the functor ids of the predicates a
    /// <c>:- disable_debug.</c> region covered. A predicate's name is mangled
    /// (<c>module$name</c>) if it is module-local and left bare if it is public or
    /// dynamic, and which of those it is has not been decided at the point the
    /// directive was read — so both spellings are interned and the set holds
    /// whichever the compiler ends up grouping by. Interning a functor that never
    /// gets used costs an int.</summary>
    /// <summary>ADR-035 — every predicate of a module the user did not write is
    /// implicitly <c>:- disable_debug.</c>: the prelude, the CLP libraries. Stepping
    /// into <c>append/3</c> and landing in library source nobody asked to see is the
    /// oldest annoyance in debugging, and the library is not what the user is debugging.
    ///
    /// <para>This has to be recorded rather than inferred from the flag at compile time,
    /// because the library's clauses are RE-compiled at query setup, by which point the
    /// engine's <c>compile_mode</c> is whatever the user's program set — so without this
    /// the library would silently become debuggable, take stop sites, and attribute them
    /// to the user's file.</para></summary>
    /// <param name="dynamicsOnly">Only the module's dynamic predicates: those
    /// of a module of an attached library whose code is not in yet.</param>
    internal void MarkModuleNonDebuggable(string moduleName, bool dynamicsOnly = false)
    {
        E._nonDebuggableModules.Add(moduleName);
        if (!E._modules.TryGetValue(moduleName, out var module)) return;
        var specs = new HashSet<(string Name, int Arity)>();
        if (dynamicsOnly)
        {
            foreach (int fid in module.DynamicFunctors) AddSpecOf(specs, fid);
            E._nonDebuggableFunctors.UnionWith(ResolveNonDebuggableFids(specs, moduleName));
            return;
        }
        foreach (var clause in module.Clauses)
            if (TryReadClauseHead(clause, out var spec))
                specs.Add(spec);
        // A precompiled (bundle) module carries no AST at load time — its
        // predicates are the manifest's defined sets instead. Without these, a
        // baked prelude marked "non-debuggable" resolved zero functors, and a
        // debug-compiled program stepped into permutation/2 with the prelude's
        // recompiled sites attributed to the user's own file.
        foreach (int fid in module.PublicFunctors) AddSpecOf(specs, fid);
        foreach (int fid in module.ExportFunctors) AddSpecOf(specs, fid);
        foreach (int fid in module.DynamicFunctors) AddSpecOf(specs, fid);
        if (E._precompiledModuleLocals.TryGetValue(moduleName, out var locals))
            foreach (int fid in locals) AddSpecOf(specs, fid);
        E._nonDebuggableFunctors.UnionWith(ResolveNonDebuggableFids(specs, moduleName));
    }

    private static void AddSpecOf(HashSet<(string Name, int Arity)> specs, int fid)
    {
        var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
        if (Shumway.Core.AtomTable.GetById(atomId) is { } atom)
            specs.Add((atom.Name, arity));
    }



    private static HashSet<int> ResolveNonDebuggableFids(
        HashSet<(string Name, int Arity)> specs, string moduleName)
    {
        var fids = new HashSet<int>();
        foreach (var (n, a) in specs)
        {
            fids.Add(FunctorTable.Intern(AtomTable.Intern(n, permanent: true).Id, a));
            fids.Add(FunctorTable.Intern(
                AtomTable.Intern($"{moduleName}${n}", permanent: true).Id, a));
        }
        return fids;
    }

    /// <summary>ADR-035 — the <see cref="DebugSiteTable"/> file the consult in
    /// progress is reading. Defaults to the synthetic <c>&lt;string&gt;</c> file
    /// that <see cref="ConsultString"/> sources belong to.</summary>


    /// <summary>Runtime <c>consult/1</c> — a consult invoked from a live query.
    /// Same as <see cref="ConsultFile"/> but marks the consult as mid-query so
    /// source-declared dynamic clauses land in the live dispatch too (a later
    /// call in the same query sees them, matching a runtime <c>assertz</c> and
    /// the ISO logical update view). Save/restore keeps nested consults sound.</summary>
    internal void ConsultFileLive(string path, Activation liveEngine, string? intoModule = null)
    {
        var prev = E._liveConsultEngine;
        E._liveConsultEngine = liveEngine;
        try { ConsultFile(path, intoModule); }
        finally { E._liveConsultEngine = prev; }
    }

    /// <summary>Runtime <c>reconsult/1</c>: <see cref="ReconsultFile(string)"/> made
    /// visible to the rest of the query that called it, as
    /// <see cref="ConsultFileLive"/> does for <c>consult/1</c>.</summary>
    internal void ReconsultFileLive(string path, Activation liveEngine, string? intoModule = null)
    {
        var prev = E._liveConsultEngine;
        E._liveConsultEngine = liveEngine;
        try { ReconsultFile(path, intoModule); }
        finally { E._liveConsultEngine = prev; }
    }

    /// <summary>Directory of the file currently being consulted (null for a
    /// raw <see cref="ConsultString"/>) — the base `:- include/1` paths
    /// resolve against.</summary>


    /// <summary>classical <c>reconsult/1</c> semantics: for
    /// every <c>Name/Arity</c> the file defines in its target module,
    /// abolish any pre-existing clauses (static <em>and</em> dynamic),
    /// then load the file. Predicates the file doesn't mention are left
    /// untouched — the difference vs <see cref="ConsultFile"/>, which
    /// appends and would duplicate clauses on every reload.
    ///
    /// <para>For <c>.shum</c> bundles: each entry's
    /// <see cref="BundleEntry.Defined"/> list (when populated by
    /// <c>shumway-link</c>) names every predicate the bundle owns; we
    /// abolish those in their respective target modules and then go
    /// through <see cref="E.LoadBundle(Bundle)"/>. For entries with no
    /// <c>Defined</c> list (hand-built bundles), we fall back to
    /// parsing the entry source.</para>
    ///
    /// <para>Static predicates are replaced silently — the immutability
    /// invariant applies to the compiled-code level, while the clause
    /// store this method edits is the source-of-truth that the next
    /// query recompiles from. This matches the SWI / GProlog
    /// edit-reload workflow.</para></summary>
    public void ReconsultFile(string path) => ReconsultFile(path, intoModule: null);

    internal void ReconsultFile(string path, string? intoModule)
    {
        ArgumentNullException.ThrowIfNull(path);
        path = ResolveSourcePath(path, E._flags.ArityCompat);
        if (path.EndsWith(".shum", StringComparison.OrdinalIgnoreCase))
        {
            var bundle = BundleReader.ReadFromFile(path);
            foreach (var entry in bundle.Entries)
            {
                string targetModule = string.IsNullOrEmpty(entry.ModuleName)
                    ? PrologEngine.DefaultModuleName : entry.ModuleName;
                HashSet<int> defined;
                if (entry.Defined.Count > 0)
                {
                    defined = new HashSet<int>(entry.Defined.Count);
                    foreach (var d in entry.Defined)
                        defined.Add(FunctorTable.Intern(
                            AtomTable.Intern(d.Indicator.Name, permanent: true).Id,
                            d.Indicator.Arity));
                }
                else
                {
                    (_, defined) = ScanSourceForDefinedHeads(entry.Source);
                }
                foreach (int fid in defined)
                    AbolishPredicateInModule(targetModule, fid);
            }
            E.RecordingImport(() => E.LoadBundleDirectiveText("reconsult", path), () =>
            {
                E.LoadBundleLinkingLive(() => E.LoadBundleCore(bundle, bundleDir: null));
                E.ImportLoadedBundleIntoUser();
            });
        }
        else
        {
            // Through the same path as ConsultFile, not ReconsultString: a file
            // reloaded as bare text would lose the directory its own relative
            // includes and use_module targets resolve against.
            LoadSourceFile(path, reconsult: true, intoModule);
        }
    }

    /// <summary>Loads <paramref name="source"/> as <see cref="ReconsultFile"/>
    /// would: what the engine knows about the predicates it defines becomes what
    /// this text says, rather than that plus whatever an earlier load left. The
    /// path an editor takes — loading the same buffer twice must not double its
    /// clauses.</summary>
    public void ReconsultString(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ConsultStringInner(source, recordInHistory: true, reconsult: true);
    }

    /// <summary>light reader pass over a source string,
    /// returning the target module name (the <c>:- module/1</c>
    /// directive's argument, or <see cref="PrologEngine.DefaultModuleName"/> if
    /// absent) and the set of head functor ids of every non-directive
    /// clause. Used by <see cref="ReconsultFile"/> to know what to
    /// abolish before loading. Parses the source twice (the subsequent
    /// <see cref="ConsultString"/> reads it again) — the cost is
    /// acceptable for the developer edit-reload path.</summary>
    private (string ModuleName, HashSet<int> HeadFunctorIds) ScanSourceForDefinedHeads(
        string source)
    {
        var rawClauses = new ClauseReader(
            new Lexer(source, E._flags.CharConversionEnabled ? E._flags.CharConversion : null),
            E._operators, E._flags)
        { ModuleLayerProvider = E.ModuleOperatorLayer }.ReadAll().ToList();
        string moduleName = PrologEngine.DefaultModuleName;
        var heads = new HashSet<int>();
        foreach (var clause in rawClauses)
        {
            if (clause.Kind == ClauseKind.Directive)
            {
                if (clause.Term is CompoundTerm dWrap && dWrap.Args.Length == 1
                    && TryReadModuleDirective(dWrap.Args[0], out string? name))
                    moduleName = name;
                continue;
            }
            heads.Add(HeadFunctorIdOf(clause));
        }
        return (moduleName, heads);
    }

    /// <summary>Records what this consult's <c>:- discontiguous</c> and
    /// <c>:- multifile</c> directives declared, under the predicate each
    /// names: a modern module's own <c>M$p</c>, the bare functor in the legacy
    /// world, the qualifying module's for <c>:- multifile(M:p/N)</c>. A
    /// declared predicate exists with no clauses, so a call to it fails.</summary>
    private void CommitDeclarations(ModuleManifest manifest, string moduleName, bool ownsDynamics,
        HashSet<int>? pendingDiscontiguous, List<(string Owner, int Key)>? pendingMultifileKeys)
    {
        HashSet<int>? discontiguous = pendingDiscontiguous;
        if (discontiguous is not null && ownsDynamics)
        {
            discontiguous = new HashSet<int>();
            foreach (int fid in pendingDiscontiguous!)
                discontiguous.Add(PrologEngine.IsGlobalHookFunctor(fid)
                    ? fid : PrologEngine.MangleFunctor(moduleName, fid));
        }
        if (discontiguous is not null)
        {
            manifest.DiscontiguousFunctors.UnionWith(discontiguous);
            foreach (int fid in discontiguous) E.StaticDeclared(manifest, fid);
        }
        HashSet<int>? multifile = null;
        if (pendingMultifileKeys is not null)
        {
            multifile = new HashSet<int>();
            foreach (var (owner, key) in pendingMultifileKeys)
            {
                multifile.Add(key);
                var target = owner == moduleName || !E._modules.TryGetValue(owner, out var other)
                    ? manifest : other;
                target.MultifileFunctors.Add(key);
                E.StaticDeclared(target, key);
            }
        }
        E.RecordDeclaredEmpty(discontiguous, multifile);
    }

    /// <summary>The static clauses the <paramref name="declared"/> predicates
    /// have in <paramref name="moduleName"/> go to the dynamic store, ahead of
    /// the clauses the source being consulted gives them. Adds each such
    /// functor to <paramref name="moved"/>.</summary>
    private void MoveStaticClausesToDynamic(List<(int Key, int Fid, string? Qualifier)> declared,
        string moduleName, Func<ModuleRewrite.Context> multifileCtx, ref HashSet<int>? moved, bool named = false)
    {
        Dictionary<int, int>? keyOf = null;
        foreach (var (key, fid, qualifier) in declared)
            if ((named ? qualifier == moduleName : qualifier is null || qualifier == moduleName)
                && E._dynStore.IsDynamic(key)
                && E.MayHaveStaticClauses(fid))
                (keyOf ??= new())[fid] = key;
        if (keyOf is null || !E._modules.TryGetValue(moduleName, out var manifest)) return;
        // One pass over the module for all of them, as the abolish below.
        List<(int Fid, Clause Clause)>? taken = null;
        int kept = 0;
        for (int i = 0; i < manifest.Clauses.Count; i++)
        {
            var c = manifest.Clauses[i];
            if (c.Kind != ClauseKind.Directive && HeadFunctorIdOf(c) is int hf && keyOf.ContainsKey(hf)
                && DynamicForm(c) is { } d)
            {
                (taken ??= new()).Add((hf, d));
                continue;
            }
            if (kept != i) manifest.Clauses[kept] = c;
            kept++;
        }
        if (taken is null) return;
        manifest.Clauses.RemoveRange(kept, manifest.Clauses.Count - kept);
        E.StaticClausesEdited(manifest);
        foreach (var (fid, c) in taken)
        {
            (moved ??= new()).Add(fid);
            int key = keyOf[fid];
            int at = StoreDynamicClause(c, key, moduleName, isMultifile: false, multifileCtx,
                insertAt: -1, ownsDynamics: key != fid);
            // The chain holds the clause the store does.
            if (E._liveConsultEngine is { } le) E.AppendDynamicClauseIncremental(le, key, E._dynStore[key][at]);
        }

        // A grammar rule is stored by the clause it translates to, as the
        // routing of a dynamic predicate's clauses does; one that does not
        // translate to a single clause stays where it is.
        Clause? DynamicForm(Clause c)
        {
            if (c.Kind != ClauseKind.DcgRule) return c;
            var t = Shumway.Compiler.Parsing.DcgTransform.Apply(new[] { c }, failFast: !E._flags.DebugCodegen);
            return t.Count == 1 && t[0].Kind != ClauseKind.DcgRule ? t[0] : null;
        }
    }

    /// <summary>abolishes the named functor in the given
    /// module: drops every matching clause from the module manifest
    /// (and removes the functor from any companion sets:
    /// PublicFunctors / DiscontiguousFunctors / MultifileFunctors /
    /// ModeDeclarations), then — if the functor was dynamic at all —
    /// calls <see cref="E.AbolishDynamic(int)"/> to clear runtime state.
    /// Module-scoped, so other modules' clauses for the same functor
    /// are left alone (matters for multifile predicates).</summary>
    private void AbolishPredicateInModule(string moduleName, int fid)
        => AbolishPredicatesInModule(moduleName, new HashSet<int> { fid });

    // One pass over the module's clauses for all of them: a reconsult of a
    // file into a large module abolishes thousands of predicates, and a pass
    // per predicate walked the module once for each.
    /// <summary>Abolishes what <paramref name="fids"/> name in the module.
    /// With <paramref name="staysDynamic"/>, a dynamic predicate the load
    /// keeps dynamic is the one named there; otherwise each dynamic one.</summary>
    private void AbolishPredicatesInModule(string moduleName, HashSet<int> fids,
        HashSet<int>? staysDynamic = null)
    {
        if (fids.Count == 0) return;
        if (E._modules.TryGetValue(moduleName, out var manifest))
        {
            int kept = 0;
            for (int i = 0; i < manifest.Clauses.Count; i++)
            {
                if (!fids.Contains(HeadFunctorIdOf(manifest.Clauses[i])))
                {
                    if (kept != i) manifest.Clauses[kept] = manifest.Clauses[i];
                    kept++;
                }
            }
            if (kept < manifest.Clauses.Count)
            {
                manifest.Clauses.RemoveRange(kept, manifest.Clauses.Count - kept);
                E.StaticClausesEdited(manifest);
            }
            foreach (int fid in fids)
            {
                manifest.PublicFunctors.Remove(fid);
                manifest.ModeDeclarations.Remove(fid);
            }
        }

        bool ownsDynamics = E.ModuleOwnsDynamics(moduleName);
        foreach (int fid in fids)
        {
            int key = ownsDynamics ? PrologEngine.MangleFunctor(moduleName, fid) : fid;
            if (manifest is not null)
            {
                manifest.DiscontiguousFunctors.Remove(key);
                manifest.MultifileFunctors.Remove(key);
            }
            if (!E._dynStore.IsDynamic(key) && !E._dynStore.HasClauses(key)) continue;
            // In a deferred load a predicate that stays dynamic loses its
            // clauses in the goal's chain, and the layout stays. One that
            // stops being dynamic marks the program stale.
            if (E._dynStore.IsDynamic(key) && staysDynamic?.Contains(key) != false
                && E.DefersLoad(E._consultDepth) && E._liveConsultEngine is { } goal)
                E.ClearDynamicClauses(goal, key, keepLayout: true);
            // Any other load inside a query goes through abolish's path, as
            // WithdrawMultifileClauses does: the query's view drops the old
            // clauses now. Kept there, the file's own goals saw old and new,
            // and the reconciliation at the end rebuilt the chain the load
            // had just extended.
            else if (E._liveConsultEngine is { } live)
                E.AbolishDynamic(live, key);
            else
                E.AbolishDynamic(key);
        }

        // The trimmed manifest is caught by the per-module transform cache's
        // fingerprint at the next product build (the regenerating module
        // drops its old head fids, trimmed ones included) — only the merged
        // view and the static link need to drop here. A deferred load keeps
        // both: the goal links what the load defines in their place (ADR-015,
        // clause selection amendment).
        E._skipCompileMergedCache = null;
        if (E.DefersLoad(E._consultDepth)) return;
        E._staticLink = null;
        E.InvalidatePersistent();
    }

    public void ConsultString(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        try { ConsultStringInner(source, recordInHistory: true); }
        catch (Shumway.Compiler.Parsing.ParseException ex) { throw AsSyntaxError(ex); }
    }

    /// <summary>Cached parse of the internal prelude. The prelude source is a
    /// compile-time constant, consulted identically into every fresh engine
    /// with default operators/flags and no operator/flag directives that would
    /// make the parse engine-dependent — so its <see cref="ClauseReader"/>
    /// output (the bulk of each engine's construction cost) is parsed once and
    /// the immutable AST shared across engines. Compilation to WAM still
    /// happens lazily per engine at query setup, exactly as a fresh parse
    /// would, so engine state and behaviour are unchanged.</summary>
    private static List<Clause>? s_preludeClauses;

    internal void ConsultStringInner(string source, bool recordInHistory,
        string? moduleNameFallback = null, bool reconsult = false,
        bool librarySource = false, bool intoModule = false, LoadingFile? file = null)
    {
        // A dialect shim / compat library consult: its predicates are library
        // surface, not the user's program — record their functors like the
        // prelude's so listing/0 and predicate_property/2 classify them
        // built_in instead of listing them among the program's own.
        if (librarySource) _pendingLibrarySource = true;
        // ADR-036 — serialized against AddBreakpoint (same gate as query setup): a
        // debug session's idle watcher arms breakpoints from its own thread, and an
        // arm's EnsureCodeLinked racing this method's cache invalidation tears the
        // code space — predicates vanish (existence_error on a consulted predicate)
        // and stray bytes read as reserved_invalid opcodes. The launch flow made the
        // race routine: breakpoints arrive moments before the post-configure consult.
        // Reentrancy is safe: a directive's query setup takes the same lock on this
        // same thread.
        lock (E.DebugArmGate)
        {
            // prolog_load_context(module, _) — save/restore around (possibly
            // nested) consults so a hook always sees the module being loaded now.
            string? prevLoadModule = E._currentLoadModule;
            long prevLoadSerial = E._currentLoadSerial;
            E._currentLoadSerial = E.NextLoadSerial();
            E._consultDepth++;
            // No new Tier-1 promotions while program text is loading: a
            // predicate the load is still extending (the expansion hooks above
            // all) must not be compiled from the clauses it has so far. The
            // goals the load runs once its clauses are in place lift it
            // (RunConsultGoal), and a load one of them makes leaves it lifted.
            bool wasSuspended = E.IlPromotion.PromotionsSuspended;
            E.IlPromotion.PromotionsSuspended = true;
            if (recordInHistory)
                E._consultHistory.Add(new SavedSource(source, file?.Path, moduleNameFallback,
                    intoModule, reconsult, nested: _recordedConsults > 0));
            if (recordInHistory) _recordedConsults++;
            // One operator-collection frame per consult: a `:- op` applied
            // during this source's parse is attributed to the module it
            // commits (nested use_module loads get their own frame).
            E.PushOpCollection();
            string? prevMultifileSource = _multifileSource;
            ContiguityState? prevContiguity = _contiguity;
            _contiguity = new ContiguityState();
            var prevDeclared = _declaredUncommitted;
            string? prevEarlyHook = _earlyHookOpen;
            _declaredUncommitted = null;
            _earlyHookOpen = null;
            try
            {
                ConsultStringLocked(source, moduleNameFallback, reconsult, intoModule, file);
            }
            catch (Exception ex) when (ex is not IRunExit)
            {
                UndoUncommitted();
                throw;
            }
            finally
            {
                _declaredUncommitted = prevDeclared;
                _earlyHookOpen = prevEarlyHook;
                if (recordInHistory) _recordedConsults--;
                _multifileSource = prevMultifileSource;
                _contiguity = prevContiguity;
                E.PopOpCollection();
                E._currentLoadModule = prevLoadModule;
                E._currentLoadSerial = prevLoadSerial;
                E._consultDepth--;
                E.IlPromotion.PromotionsSuspended = wasSuspended;
            }
        }
    }

    // What the segment being read has done to the engine before its commit:
    // the dynamic predicates its declarations made, and the hidden module of
    // its early hooks. A load that throws there takes them back.
    private List<int>? _declaredUncommitted;
    private string? _earlyHookOpen;

    private void UndoUncommitted()
    {
        if (_declaredUncommitted is { } declared)
            foreach (int key in declared)
            {
                if (E._dynStore.TryGetClauses(key, out var clauses) && clauses.Count > 0) continue;
                E._dynStore.UnmarkDynamic(key);
                E._dynStore.RemoveSlot(key);
                E._dynamicDeclaringModule.Remove(key);
                E.InvalidateDynamicCache(key);
            }
        _declaredUncommitted = null;
        if (_earlyHookOpen is { } hidden)
        {
            E._modules.Remove(hidden);
            E.DropStaticClauseCaches();
            E._hookIndexValid = false;
            E.InvalidatePersistent();
        }
        _earlyHookOpen = null;
    }

    // The consults in progress that save_state/1 records. One inside another
    // is made by it again when the state is restored.
    private int _recordedConsults;

    internal bool RecordingConsult => _recordedConsults > 0;

    internal void InsideRecorded(Action load)
    {
        _recordedConsults++;
        try { load(); }
        finally { _recordedConsults--; }
    }

    /// <summary>Loads a source of a saved state as it was loaded the first
    /// time. The text of a file is in <c>_sourcesInMemory</c>.</summary>
    internal void LoadAgain(SavedSource source)
    {
        string? into = source.IntoModule ? source.Module : null;
        if (source.Path is { } path) LoadSourceFile(path, source.Reconsult, into);
        else ConsultStringInner(source.Text, recordInHistory: true, moduleNameFallback: source.Module,
            reconsult: source.Reconsult, intoModule: source.IntoModule);
    }

    // Set (and consumed) by ConsultStringInner for shim/compat sources —
    // single-threaded under DebugArmGate, cleared when the consult completes.
    private bool _pendingLibrarySource;

    // Set by LoadIntoDatabase, consumed by the first consult it starts: a
    // load that the text's own goals start is not part of it.
    private bool _pendingIntoDatabase;

    /// <summary>Runs <paramref name="load"/> with the consult it starts going
    /// into the database: Arity's <c>consult/1</c> and <c>reconsult/1</c>
    /// (ADR-040, Arity amendment).</summary>
    internal void LoadIntoDatabase(Action load)
    {
        _pendingIntoDatabase = true;
        try { load(); }
        finally { _pendingIntoDatabase = false; }
    }

    // The key the consult in progress records its multifile clauses under
    // (_multifileClauses); null for the prelude and the library shims, which
    // no reload withdraws.
    private string? _multifileSource;

    // Where the contiguity check of the source in progress stands: a goal
    // directive splits the source into segments, and a predicate is one
    // across them.
    private ContiguityState? _contiguity;

    private sealed class ContiguityState
    {
        public int? Current;
        public readonly HashSet<int> Closed = new();
    }

    private void ConsultStringLocked(string source, string? moduleNameFallback, bool reconsult, bool intoModule, LoadingFile? file)
    {
        long editsBefore = E.StaticClauseEdits;
        // The static program is about to change. The compiled-predicate cache
        // is not cleared wholesale: the per-module transform cache fingerprints
        // each manifest at the next product build and drops exactly the
        // changed modules' predicates — an unchanged library keeps its
        // compiled code across another file's consult. The merged view and
        // the ADR-015 cached static linked region do go stale, unless a goal
        // that owns the buffer runs the load: the host adopts its link at the
        // end (ADR-015, clause selection amendment).
        E._skipCompileMergedCache = null;
        if (!E.TryDeferLoad(E._consultDepth))
        {
            E._staticLink = null;
            E.InvalidatePersistent();
        }
        // The clause stream. Incremental consult — like `:- op`, a directive
        // takes effect for every clause that follows it in the same source: the
        // stream is consumed lazily (below) so a `:- use_module` /
        // `:- set_prolog_flag` executed in the loop registers its operators /
        // flags into E._operators before the next clause is parsed. An included
        // file is read by the same reader, from where the loop reaches its
        // directive (ISO 7.4.2.7, SourceInclusion). Only the prelude is read
        // eagerly: its parse is cached process-wide.
        //
        // ADR-035 — every position a consult produces knows which file it came
        // from; the FileId travels with the position because compilation happens
        // at query setup, long after this read.
        bool preludeSource = ReferenceEquals(source, Prelude.Source);
        bool librarySource = _pendingLibrarySource;
        _pendingLibrarySource = false;
        bool intoDatabase = _pendingIntoDatabase;
        _pendingIntoDatabase = false;
        ClauseReader? liveReader = null;
        IEnumerable<Clause> rawClauses;
        if (preludeSource)
        {
            // The prelude AST is cached process-wide (s_preludeClauses), so its
            // parse must not depend on which engine constructs first: default
            // flags and operators, never E._flags — an arity_compat engine's
            // lexer would read the prelude's `{G}` DCG clauses as ADR-022
            // native-goal blocks and every later engine would share the
            // poisoned AST (cross-process children then die in '$native_run').
            if (s_preludeClauses is not { } list)
            {
                list = new ClauseReader(
                    new Lexer(source) { FileId = E._debugFileId },
                    Shumway.Compiler.Parsing.OperatorTable.Default(),
                    new Shumway.Compiler.Parsing.PrologFlags()).ReadAll().ToList();
                System.Threading.Volatile.Write(ref s_preludeClauses, list);
            }
            rawClauses = list;
            // Recorded so predicate_property/2 reports the prelude's predicates
            // as built_in (they are library predicates in Prolog, not
            // user-defined); a directive has no head.
            foreach (var c in list)
                if (c.Kind != ClauseKind.Directive)
                    E._preludeFunctors.Add(HeadFunctorIdOf(c));
        }
        else
        {
            // Lazy: each clause is parsed on demand as the loop pulls it, so a
            // directive executed mid-loop affects the parse of the clauses after it.
            liveReader = new ClauseReader(
                new Lexer(source, E._flags.CharConversionEnabled ? E._flags.CharConversion : null)
                { FileId = E._debugFileId },
                E._operators, E._flags)
            { ModuleLayerProvider = E.ModuleOperatorLayer };
            // A user file recovers per clause, in the text an include brings in
            // as in its own. A library source does not: it is engine-internal,
            // and one silently short of a clause is a broken engine.
            rawClauses = librarySource ? liveReader.ReadAll() : ReadRecovering(liveReader, E);
        }

        // a source-carrying bundle entry consults under the
        // entry's module name (the per-file fallback ShmoCompiler resolved
        // at compile time), so two module-less files keep their own local
        // namespaces instead of merging into a rolling "user" module. A
        // plain ConsultString (no fallback) keeps the historic behaviour.
        string moduleName = string.IsNullOrEmpty(moduleNameFallback)
            ? PrologEngine.DefaultModuleName
            : moduleNameFallback!;   // ! for net48: its IsNullOrEmpty lacks the NotNullWhen flow annotation
        // prolog_load_context(module, _): the module of the file being loaded,
        // updated when the :- module directive is seen below.
        E._currentLoadModule = moduleName;
        bool moduleDirectiveSeen = false;
        // ADR-059 (Arity amendment): a public, dynamic or multifile
        // declaration is refused where a clause for the name would be, with
        // the same report. Dynamic or multifile, assert would add to a system
        // predicate; public, it would be a second public of the prelude's.
        // Under arity_compat a declared name is never the module's own, so
        // the rule of a public or dynamic definition applies.
        HashSet<int>? refusedDeclarations = null;
        bool RefusesDeclaration(int fid, string n, int a, string? target)
        {
            if (preludeSource) return false;
            string? report;
            if (E._flags.ArityCompat && ReftypeInterface.RefusesDeclaration(n, a))
                report = ReftypeInterface.IsInterfacePredicate(n, a) ? null
                    : $"warning: redefinition of builtin {n}/{a} ignored (arity_compat)";
            else
            {
                string owner = target ?? moduleName;
                var context = owner != PrologEngine.DefaultModuleName ? HeadContext.Module
                    : librarySource ? HeadContext.GlobalLibrary : HeadContext.GlobalProgram;
                switch (HeadVerdict(fid, context))
                {
                    case HeadRule.Refuse:
                        report = $"error: no permission to modify static procedure ({n})/{a} — declaration ignored";
                        break;
                    case HeadRule.Drop:
                        report = null;
                        break;
                    case HeadRule.Attached:
                        report = E.AttachedOffering(fid) is var (module, library)
                            ? $"error: {n}/{a} is defined by module {module} of bundle({library}); declaration ignored"
                            : null;
                        break;
                    default:
                        return false;
                }
            }
            if ((refusedDeclarations ??= new HashSet<int>()).Add(fid) && report is not null) E.Warn(report);
            return true;
        }
        var publics = new HashSet<int>();
        // ADR-038 — a `:- module(Name, [Exports])` module is export-qualified:
        // its exports go here (mangled, importable) and not into `publics`, so it
        // contributes nothing to the bare-global namespace. `pendingImports` maps
        // each imported bare functor id → the export-qualified module providing it.
        bool isExportQualified = false;
        // ADR-038 (amendment): the world the module's clauses compile in,
        // fixed here. Modern (its dynamics its own) for an export-qualified
        // module with arity_compat off, and for a file loaded into a module
        // by M:consult(File); legacy for everything else.
        bool ownsDynamics = intoModule && !E._flags.ArityCompat;
        if (intoModule && !E._modules.ContainsKey(moduleName)) E.CreateModuleByName(moduleName);
        var exports = new HashSet<int>();
        Dictionary<int, string>? pendingImports = null;
        List<string>? pendingImportedModules = null;
        // What those took from a file that is still loading.
        List<(LoadingFile File, AwaitedImport Import)>? pendingAwaited = null;
        List<string>? pendingAttachedLibraries = null;
        var clauses = new List<Clause>();
        // ADR-055: the clauses this source defines for another module
        // (`M:Head :- Body`), static ones, by target. They join M's manifest
        // at the commit; a dynamic one joins `clauses`, bound for the store
        // under its target's key.
        List<(string Target, Clause Clause)>? foreignStatic = null;
        Dictionary<Clause, (int Key, string Target)>? foreignDynamic = null;
        // The predicates this source declares dynamic (with the module a
        // qualified declaration names), and those whose static clauses went.
        List<(int Key, int Fid, string? Qualifier)>? declaredDynamic = null;
        HashSet<int>? staticTurnedDynamic = null;
        // The same for the predicates of other modules, by module.
        Dictionary<string, HashSet<int>>? turnedElsewhere = null;
        HashSet<int>? pendingDiscontiguous = null;
        HashSet<int>? pendingMultifile = null;
        List<(string Owner, int Key)>? pendingMultifileKeys = null;
        HashSet<int>? metaTemplatesChanged = null;
        HashSet<int>? tabledFunctors = null;
        HashSet<int>? tabledDynamic = null;
        // ADR-077: a tabled predicate is dynamic, or multifile, under its
        // kept name: the functor a declaration of fid stands for.
        int KeptIfTabled(int fid, string? qualifier)
        {
            if (!(qualifier is null && tabledFunctors?.Contains(fid) == true)
                && !E.Tables.DeclaredIn.Contains((qualifier ?? moduleName, fid)))
                return fid;
            int kept = TableSpace.KeptFunctor(fid);
            E.Tables.KeptDynamics.Add(qualifier is not null ? E.DatabaseFunctorFor(qualifier, kept)
                : ownsDynamics ? PrologEngine.MangleFunctor(moduleName, kept) : kept);
            return kept;
        }
        Dictionary<int, List<Shumway.Compiler.Modes.ModeDeclaration>>? pendingModes = null;
        List<Term>? initializationGoals = null;
        // ADR-015, amendment on the order of a file's directives: a goal
        // directive, and a condition only a goal answers, stop the reading.
        // The text read up to the stop commits as a segment, the goal runs,
        // and the reading goes on from the stop. The state declared above the
        // label `nextSegment` lives for the whole file, except what is reset
        // there.
        int commits = 0;
        // Whether a segment committed under the file's module: the first one
        // replaces the module's previous load, the later ones add to it. Not
        // the first commit when `:- module/2` stands below other text.
        bool moduleCommitted = false;
        // What earlier segments mentioned (a clause, a dynamic declaration):
        // a reconsult replaces a predicate at its first mention only, and a
        // condition knows them.
        var headsAbove = new HashSet<int>();
        // Earlier segments' clauses: the module-local names of a later one.
        var clausesAbove = new List<Clause>();
        int segmentItems = 0;
        Term? segmentGoal = null;
        Term? segmentCondition = null;
        // The deferral a stop opened after its goal, while nothing is
        // committed in it: ended with nothing more, it is dropped, so the
        // next setup adopts no load that changed nothing.
        bool deferralOnlyReopened = false;
        // ADR-022 — accumulated raw text of this consult's `:- c` regions (the
        // captured `$native_decls` directives), parsed into the C symbol table
        // for the embedded native-block transform below.
        System.Text.StringBuilder? nativeDecls = null;
        // ADR-035 — `:- disable_debug.` / `:- enable_debug.` are positional: each
        // one sets the debuggability of the clauses that follow it, until the
        // next such directive or the end of the file. So a module can hand the
        // debugger the predicates worth stepping through and keep the rest
        // compiled for speed.
        bool debuggableHere = true;
        HashSet<(string Name, int Arity)>? nonDebuggable = null;

        // term_expansion / goal_expansion — expand each raw term (a clause or a
        // `:- Directive`) before the directive/clause loop below. term_expansion
        // may turn one term into several (or drop it); goal_expansion rewrites each
        // body goal. C# hooks run first, then the Prolog `term_expansion/2` /
        // `goal_expansion/2` predicates (if defined and already compiled — i.e.
        // loaded by a prior consult; a hook defined later in this same file does not
        // yet apply here — pre-load the shim). Pre-scan for the `:- module` name so
        // a hook / prolog_load_context sees the file's module (the loop sets it too,
        // but only when it reaches the directive).
        bool hasTermExp = E.HasTermExpansions || E.HasPrologTermExpansion
            || E.HasPrologTermExpansion6;
        bool hasGoalExp = E.HasGoalExpansions || E.HasPrologGoalExpansion;

        // Early in-file hook activation state (see the loop below). Declared
        // before ExpandRawClause so the local function can consult it.
        bool sawInFileHook = false;
        bool earlyHooksActive = false;
        string? earlyHookModuleName = null;
        string? earlyHookPredName = null;

        // Per-clause term_expansion / goal_expansion — applied inline in the loop
        // (not a pre-pass over the whole file) so it composes with incremental
        // consult: a raw clause is expanded with whatever hooks are live by the
        // time the loop reaches it. `-->` is a core construct owned by DcgTransform
        // (ClausePipeline) — it handles the full body grammar including a bare `->`
        // if-then — so a DCG rule is left untouched here even when a library's
        // term_expansion is loaded (Scryer's dcgs.pl throws representation_error on
        // a bare `->`; clpz's non-core `++>` still runs through its own hook).
        List<Clause> ExpandRawClause(Clause rc)
        {
            // A mid-consult `:- use_module` can define a hook after this was first
            // computed (clpz use_modules atts, whose term_expansion then expands
            // clpz's own later `:- attribute`). Re-check while still false — once a
            // hook exists it stays for the rest of the consult, so this settles to
            // a no-op. (Cheap: a cached static-head lookup.)
            if (!hasTermExp && !hasGoalExp)
            {
                hasTermExp = E.HasTermExpansions || E.HasPrologTermExpansion
                    || E.HasPrologTermExpansion6;
                hasGoalExp = E.HasGoalExpansions || E.HasPrologGoalExpansion;
            }
            if (rc.Kind is ClauseKind.DcgRule or ClauseKind.SsuRule
                || !(hasTermExp || hasGoalExp || earlyHooksActive))
                return SingletonClause(rc);
            IReadOnlyList<Term>? repl = null;
            if (hasTermExp && E.TryPrologTermExpansion(rc.Term, out var pexp))
                repl = pexp;
            // Early in-file hooks intercept same-file directives only
            // (lazy_lists' `:- lazy_list_iterator(...)` macro directives).
            // Their clauses live renamed in the hidden module, invisible to the
            // global hook aggregate — an early hook may lack helpers defined
            // later in its file (clpz's goal_expansion calls list_goal_/3 from
            // further down), so it must never run against the file's own
            // ordinary clauses; the deferred re-expansion pass covers those.
            // A throw from a partial hook means "cannot expand", not "abort";
            // an abort/0 it calls is still one.
            if (repl is null && rc.Kind == ClauseKind.Directive
                && earlyHooksActive && earlyHookPredName is not null)
            {
                try
                {
                    if (E.TryEarlyTermExpansion(earlyHookPredName, rc.Term, out var dexp))
                        repl = dexp;
                }
                catch (Exception ex) when (ex is not PrologAbortException)
                { /* fall through: process the directive unexpanded */ }
            }
            if (repl is null)
                return SingletonClause(hasGoalExp ? E.ExpandClauseGoals(rc) : rc);
            var outl = new List<Clause>(repl.Count);
            foreach (var t in repl)
            {
                var cl = Clause.From(t);
                outl.Add(hasGoalExp ? E.ExpandClauseGoals(cl) : cl);
            }
            return outl;

            static List<Clause> SingletonClause(Clause c) => new(1) { c };
        }

        // Conditional compilation (`:- if/elif/else/endif`): a clause in an
        // inactive branch is dropped before expansion. The conditions are the
        // ones file-at-a-time compilation evaluates too (ConditionalCompilation).
        // Limitation: a `:- op` inside a skipped branch is still applied (the
        // reader applies ops eagerly at parse time).
        static int ConditionFunctor(string name, int arity) =>
            FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
        // A module that owns its dynamics keeps them under its own key.
        bool DeclaredDynamic(int fid) => E._dynStore.IsDynamic(fid)
            || (ownsDynamics && E._dynStore.IsDynamic(PrologEngine.MangleFunctor(moduleName, fid)));
        var conditional = new ConditionalCompilation(new ConditionContext(
            E._flags,
            PredicateKnown: (name, arity) =>
            {
                int fid = ConditionFunctor(name, arity);
                if (DeclaredDynamic(fid) || E._dynStore.HasClauses(fid)) return true;
                if (E._precompiledStaticPredicates.ContainsKey(fid)) return true;
                if (headsAbove.Contains(fid)) return true;
                foreach (var cl in clauses) if (HeadFunctorIdOf(cl) == fid) return true;
                return false;
            },
            Prelude: (name, arity) => E._preludeFunctors.Contains(ConditionFunctor(name, arity)),
            Dynamic: (name, arity) => DeclaredDynamic(ConditionFunctor(name, arity)),
            Multifile: (name, arity) =>
            {
                int fid = ConditionFunctor(name, arity);
                return pendingMultifile?.Contains(fid) == true || E.IsMultifileFunctor(fid);
            },
            LibraryKnown: name => E.TryResolveLibrary(name, out _),
            FileExists: name => E._directory.MayRead(name)
                && System.IO.File.Exists(E._directory.Resolve(name)),
            Unsupported: cond => E.Warn($"warning: unsupported :- if/elif condition ({cond}) — treated as false"),
            // Arity's text runs no goal while it loads.
            RunsUnknown: !E._flags.ArityCompat));

        // The reader applies some directives as it reads them: not one in a
        // branch this loop skips.
        if (liveReader is not null) liveReader.Including = () => conditional.Including;
        IEnumerator<Clause> rawEnum = rawClauses.GetEnumerator();
        // The clauses an expansion gave for one term, not all taken yet: a
        // stop among them leaves the rest to the next segment.
        List<Clause>? expanded = null;
        int expandedAt = 0;

    nextSegment:
        _declaredUncommitted = null;
        clauses = new List<Clause>();
        foreignStatic = null;
        foreignDynamic = null;
        declaredDynamic = null;
        staticTurnedDynamic = null;
        turnedElsewhere = null;
        pendingImports = null;
        pendingImportedModules = null;
        pendingAwaited = null;
        pendingAttachedLibraries = null;
        pendingMultifileKeys = null;
        metaTemplatesChanged = null;
        pendingModes = null;
        nonDebuggable = null;
        sawInFileHook = false;
        earlyHooksActive = false;
        earlyHookModuleName = null;
        earlyHookPredName = null;
        segmentItems = 0;
        segmentGoal = null;
        segmentCondition = null;
        while (true)
        {
            Clause clause;
            if (expanded is not null && expandedAt < expanded.Count)
                clause = expanded[expandedAt++];
            else
            {
                expanded = null;
                if (!rawEnum.MoveNext())
                {
                    // The text ended: what it left open says so.
                    conditional.LeaveEndedIncludes(0, WarnIfLeftOpen);
                    if (conditional.CloseAtEnd() is > 0 and var open)
                        WarnIfLeftOpen(E._currentLoadFile ?? "the text", open);
                    break;
                }
                var rawClause0 = rawEnum.Current;
                if (liveReader is not null)
                    conditional.LeaveEndedIncludes(liveReader.IncludedFiles.Count, WarnIfLeftOpen);
                // Conditional-compilation directives update the include state and are
                // consumed; a clause in an inactive branch is dropped before expansion.
                if (rawClause0.Kind == ClauseKind.Directive
                    && rawClause0.Term is CompoundTerm { Args.Length: 1 } condWrap
                    && conditional.TryConsume(condWrap.Args[0]))
                {
                    if (conditional.Unmatched is { } word)
                        E.Warn($"warning: {WhereIs(liveReader?.IncludedFile, rawClause0.Position)}: "
                            + $"':- {word}' with no ':- if' open before it; it is ignored");
                    // A condition only a goal answers is a stop.
                    if (conditional.Pending is { } pendingCondition)
                    {
                        segmentCondition = pendingCondition;
                        break;
                    }
                    continue;
                }
                if (!conditional.Including) continue;
                // ISO 7.4.2.7: the directive stands for the text of its file,
                // read next by the same reader.
                if (Shumway.Compiler.Parsing.SourceInclusion.IsIncludeDirective(rawClause0, out Term includeSpec))
                {
                    var includer = liveReader ?? throw new InvalidOperationException(
                        "the prelude includes no file");
                    int filesBefore = includer.IncludedFiles.Count;
                    Include(includer, includeSpec);
                    if (includer.IncludedFiles.Count > filesBefore)
                        conditional.EnterInclude(includer.IncludedFiles.Count, includer.IncludedFile!);
                    continue;
                }
                // Recorded so predicate_property/2 reports a library's predicates as
                // built_in (library surface, not the user's program); a directive
                // has no head.
                if (librarySource && rawClause0.Kind != ClauseKind.Directive)
                {
                    int headFid = HeadFunctorIdOf(rawClause0);
                    E._preludeFunctors.Add(headFid);
                    E._libraryFunctors.Add(headFid);
                }
                // In-file term_expansion hooks + a same-file directive that needs
                // them (lazy_lists' `:- lazy_list_iterator(...)` macro directives).
                // Hooks normally compile only when this consult commits, so
                // expansion could never intercept a directive of the same file. On
                // the first directive after a hook clause, activate them early:
                // commit the clause prefix seen so far as a hidden module. The
                // term_expansion/2 clauses are renamed to a per-activation
                // predicate — only the directive probe above consults them, so a
                // partial hook never joins the global aggregate — and its
                // goal_expansion clauses are dropped entirely. Removed again right
                // after the real commit.
                if (rawClause0.Kind == ClauseKind.Directive && sawInFileHook && !earlyHooksActive)
                {
                    earlyHooksActive = true;
                    int seq = E._earlyHookSeq++;
                    earlyHookModuleName = "$early_hooks$" + seq;
                    _earlyHookOpen = earlyHookModuleName;
                    earlyHookPredName = GeneratedNames.Prefix + "early_te$" + seq;
                    var earlyManifest = new ModuleManifest(earlyHookModuleName);
                    foreach (var pc in clauses)
                    {
                        if (TryRenameEarlyHookClause(pc, earlyHookPredName, out Clause renamed,
                                out bool dropClause))
                        {
                            if (!dropClause) earlyManifest.Clauses.Add(renamed);
                            continue;
                        }
                        earlyManifest.Clauses.Add(pc);
                    }
                    earlyManifest.PublicFunctors.Add(FunctorTable.Intern(
                        AtomTable.Intern(earlyHookPredName, permanent: true).Id, 2));
                    // The prefix's helper bodies call predicates this consult
                    // imported (lazy_lists' error/apply imports) — mirror the
                    // import table accumulated so far, as the real commit will.
                    if (pendingImports is not null)
                        foreach (var (ifid, isrc) in pendingImports)
                            earlyManifest.Imports[ifid] = isrc;
                    E._modules[earlyHookModuleName] = earlyManifest;
                    E.DropStaticClauseCaches();
                    E._hookIndexValid = false;
                    E.InvalidatePersistent();
                }
                expanded = ExpandRawClause(rawClause0);
                expandedAt = 0;
                continue;
            }
            segmentItems++;
            if (clause.Kind != ClauseKind.Directive)
            {
                // `user:term_expansion/2` / `user:goal_expansion/2` head → the
                // global expansion hook. Strip the `M:` and keep the clause here,
                // so its body resolves in this file's module (the hook functor
                // stays global regardless).
                if (TryStripHookHead(clause, out Clause stripped))
                    clause = stripped;
                else if (TrySplitForeignHead(clause, out string target, out Clause local))
                {
                    // ADR-055: `M:Head` defines Head in M, with its body run
                    // in this file's module.
                    if (target != moduleName)
                    {
                        foreach (var given in PrepareForeignClauses(local, moduleName))
                        {
                            CheckProcedureArity(given);
                            // ADR-077: a clause for the target's tabled
                            // predicate is one of its kept name.
                            Clause fc = KeptIfTabledIn(target, given);
                            // A clause of a dynamic predicate takes the ordinary
                            // road to the store, under the target's key: the
                            // global one in the legacy world, the target's own
                            // when it owns its dynamics (ADR-038, amendment).
                            if (PrologEngine.TryExtractHead(fc, out string fn, out int fa))
                            {
                                int ffid = FunctorTable.Intern(
                                    AtomTable.Intern(fn, permanent: true).Id, fa);
                                int fkey = E.ModuleOwnsDynamics(target)
                                    ? PrologEngine.MangleFunctor(target, ffid) : ffid;
                                if (E._dynStore.IsDynamic(fkey))
                                {
                                    (foreignDynamic ??= new())[fc] = (fkey, target);
                                    clauses.Add(fc);
                                    continue;
                                }
                            }
                            (foreignStatic ??= new()).Add((target, fc));
                        }
                        continue;
                    }
                    clause = local;
                }
                CheckProcedureArity(clause);
                clauses.Add(clause);
                if (!sawInFileHook && IsHookClauseHead(clause)) sawInFileHook = true;
                if (!debuggableHere && TryReadClauseHead(clause, out var headSpec))
                    (nonDebuggable ??= new()).Add(headSpec);
                continue;
            }

            // Strip the leading `:- /1` wrapper to get the directive body.
            if (clause.Term is not CompoundTerm dWrap || dWrap.Args.Length != 1) continue;
            Term body = dWrap.Args[0];
            if (E._flags.ArityCompat && ShmoCompiler.InterpExtrnAsDynamic(body) is { } interp)
                body = interp;

            // ADR-035 — the positional debug switches. Handled here, before every
            // other directive, because they carry no argument and mean nothing to
            // the rest of the pipeline.
            if (body is AtomTerm { Name: "disable_debug" }) { debuggableHere = false; continue; }
            if (body is AtomTerm { Name: "enable_debug" }) { debuggableHere = true; continue; }

            if (TryReadModuleDirective(body, out string? name, out var moduleExports))
            {
                if (moduleDirectiveSeen)
                    throw new InvalidOperationException(
                        "Multiple :- module(...) directives in one ConsultString call.");
                moduleName = name;
                E._currentLoadModule = name;   // prolog_load_context(module, _)
                moduleDirectiveSeen = true;
                // A module's file loaded again replaces what its last load
                // gave the module, its dynamic predicates too: the ones this
                // text declares are declared and seeded below.
                if (!E._flags.ArityCompat) E.DropDeclaredDynamicsOf(name!);
                // ADR-038 — the two-arg `:- module(Name, [p/N, ...])` form makes
                // this an export-qualified module: Every predicate is mangled
                // Name$x (nothing bare-global), and the export list is the
                // importable surface. The exports go to `exports`, not `publics`,
                // so two export-qualified modules can export the same name.
                if (moduleExports != null)
                {
                    isExportQualified = true;
                    ownsDynamics = !E._flags.ArityCompat;
                    foreach (var (n, a) in moduleExports)
                        exports.Add(FunctorTable.Intern(
                            AtomTable.Intern(n, permanent: true).Id, a));
                    // From here on a file it loads can import it (ADR-038).
                    file?.Declare(name!, exports);
                }
                // ADR-046 — record the op(P,T,N) entries of the export list
                // so a later use_module of this module can install them in
                // the importer's operator layer. (Parse-side activation for
                // this file already happened in the ClauseReader.)
                if (body is CompoundTerm { Args: [_, var exportListTerm] })
                {
                    var expOps = CollectExportedOps(exportListTerm);
                    if (expOps.Count > 0) E._moduleExportedOps[name] = expOps;
                }
            }
            else if (TryReadPublicDirective(body, out var publicSpecs))
            {
                // ADR-038 — inside an export-qualified module a `:- public` also
                // means "export" (mangled), not bare-global. (Assumes the module
                // directive precedes it, the conventional order.)
                var target = isExportQualified ? exports : publics;
                foreach (var (n, a) in publicSpecs)
                {
                    int fid = FunctorTable.Intern(AtomTable.Intern(n, permanent: true).Id, a);
                    if (!RefusesDeclaration(fid, n, a, null)) target.Add(fid);
                }
            }
            else if (ShmoCompiler.IsVisibleOfAll(body))
            {
                // Nothing to declare: call/1 reaches every predicate here.
            }
            else if (TryReadDynamicDirective(body, out _))
            {
                // The store is engine-wide; a module that owns its dynamics
                // keys its own by its name, and a qualified indicator names
                // another module's.
                foreach (var (qm, n, a) in ReadQualifiedSpecs(((CompoundTerm)body).Args[0], "dynamic"))
                {
                    int fid = FunctorTable.Intern(
                        AtomTable.Intern(n, permanent: true).Id, a);
                    if (RefusesDeclaration(fid, n, a, qm)) continue;
                    // term_expansion / goal_expansion stay on the static hook
                    // pipeline (same exemption as the multifile branch): SWI's
                    // record.pl declares `:- dynamic system:term_expansion/2.`,
                    // and routing its hook clauses to the dynamic store hides
                    // them from the hook runner — `:- record` then ran as a goal.
                    if (PrologEngine.IsGlobalHookFunctor(fid))
                    {
                        DeclareHook(fid);
                        continue;
                    }
                    fid = KeptIfTabled(fid, qm);
                    int key = qm is not null ? E.DatabaseFunctorFor(qm, fid)
                        : ownsDynamics ? PrologEngine.MangleFunctor(moduleName, fid) : fid;
                    if (E._dynStore.MarkDynamic(key)) (_declaredUncommitted ??= new()).Add(key);
                    (declaredDynamic ??= new()).Add((key, fid, qm));
                    // Remember the declaring module (separate compilation seeds
                    // each dynamic from its declaring module's .shmo exactly
                    // once). First declarer wins.
                    if (!E._dynamicDeclaringModule.ContainsKey(key))
                        E._dynamicDeclaringModule[key] =
                            E._currentLoadModule ?? PrologEngine.DefaultModuleName;
                    // Reserve an entry so retract on a never-asserted dynamic
                    // predicate fails cleanly instead of throwing.
                    if (!E._dynStore.HasClauses(key))
                        E._dynStore[key] = new ClauseList();
                }
            }
            else if (TryReadFunctorIndicatorDirective(body, "native", out var nativeSpecs))
            {
                // ADR-024 — `:- native fn/N` marks fn as a native function using the
                // materializer protocol (a native C function via P/Invoke, or a .NET
                // method taking a managed Reftype snapshot) rather than a plain .NET
                // interop method. The block call site materializes its reftype args.
                foreach (var (n, a) in nativeSpecs)
                {
                    E.CheckNativeCode(n);
                    E.MarkNativeFunction(n, a);
                }
            }
            else if (TryReadFunctorIndicatorDirective(body, "discontiguous", out var discSpecs))
            {
                // Store the metadata against the module that's about to be
                // committed; the writer below picks it up via the
                // `pendingDiscontiguous` capture.
                pendingDiscontiguous ??= new HashSet<int>();
                foreach (var (n, a) in discSpecs)
                    pendingDiscontiguous.Add(FunctorTable.Intern(
                        AtomTable.Intern(n, permanent: true).Id, a));
            }
            else if (TryReadFunctorIndicatorDirective(body, "multifile", out _))
            {
                pendingMultifile ??= new HashSet<int>();
                foreach (var (qm, n, a) in ReadQualifiedSpecs(((CompoundTerm)body).Args[0], "multifile"))
                {
                    int fid = FunctorTable.Intern(
                        AtomTable.Intern(n, permanent: true).Id, a);
                    if (RefusesDeclaration(fid, n, a, qm)) continue;
                    // term_expansion / goal_expansion are already global,
                    // static, multifile-accumulating hooks (pinned by
                    // IsGlobalHookFunctor). Marking one dynamic would route its
                    // clauses to the dynamic store and pre-mangle them with
                    // ModuleRewrite alone — which does not descend into once/1,
                    // catch/3 etc. — leaving a module-local call inside such a goal
                    // unmangled (clpz's `:- multifile user:term_expansion/6` whose
                    // body calls `once(duodcg_body(..))`). Keep them on the static
                    // pipeline, where MetaTransform lowers those goals first.
                    if (PrologEngine.IsGlobalHookFunctor(fid))
                    {
                        DeclareHook(fid);
                        continue;
                    }
                    pendingMultifile.Add(fid);
                    fid = KeptIfTabled(fid, qm);
                    pendingMultifile.Add(fid);
                    // A multifile predicate accumulates clauses from several
                    // sources (assert, other files) — so it is callable and
                    // must FAIL (not existence_error) when it currently has no
                    // clauses, exactly like a dynamic predicate. Register it as
                    // dynamic + reserve an empty clause slot. (Logtalk's compiler
                    // declares its hook predicates `:- multifile` and calls them
                    // before any clause is added, relying on failure.)
                    int key = qm is not null ? E.DatabaseFunctorFor(qm, fid)
                        : ownsDynamics ? PrologEngine.MangleFunctor(moduleName, fid) : fid;
                    if (E._dynStore.MarkDynamic(key)) (_declaredUncommitted ??= new()).Add(key);
                    if (!E._dynStore.HasClauses(key))
                        E._dynStore[key] = new ClauseList();
                    // What the declaration names, for the owner's manifest: the
                    // module's own predicate in the modern world, so the bare
                    // name stays undefined in the global module.
                    (pendingMultifileKeys ??= new()).Add((qm ?? moduleName, key));
                }
            }
            else if (body is CompoundTerm { Functor: "meta_predicate", Args.Length: 1 } metaDir)
            {
                // `:- meta_predicate(Spec)` (Spec is a template like `foo(0, ?, +)`,
                // possibly a ','-conjunction of them; `0..9` mark meta args). The
                // template is recorded and surfaced through predicate_property/2's
                // meta_predicate(T) — which is how Logtalk's compiler learns that a
                // goal argument needs wrapping for the calling context. Execution
                // still ignores it: our meta-call resolution already threads the
                // caller's module through variable meta-args ($mqual + MetaTransform).
                RecordMetaPredicateTemplates(metaDir.Args[0], moduleName, ref metaTemplatesChanged);
            }
            else if (body is CompoundTerm { Functor: "autoload" } autoDir
                     && (autoDir.Args.Length == 1 || autoDir.Args.Length == 2))
            {
                // SWI `:- autoload(library(X)[, Imports])` — lazy use_module.
                // Loaded eagerly (SWI itself behaves as use_module/1,2 when
                // autoloading is off), and crucially the import list is honoured:
                // no-op'ing it dropped the import table entry, so a bare call to
                // an autoloaded name died with existence_error when it finally ran
                // (record.pl autoloads current_type/3 from library(error); its
                // `:- record` expansion hook then killed the importer's consult).
                var filter = autoDir.Args.Length == 2
                    ? DirectiveImportList("autoload/2", autoDir.Args[1])
                    : null;
                string? src = E.ExecuteUseModuleDirective(autoDir.Args[0]);
                RecordLibraryLoad(autoDir.Args[0], src, filter);
            }
            else if (body is CompoundTerm { Functor: "non_counted_backtracking", Args.Length: 1 })
            {
                // Scryer directive (library(iso_ext) et al.): a predicate whose
                // backtracking does not count toward call_with_inference_limit/3.
                // Shumway has no inference-limit machinery, so this is a pure no-op —
                // recognised here only to stop the existence_error that running it as
                // a goal would raise.
            }
            else if (TryReadFunctorIndicatorDirective(body, "table", out var tableSpecs))
            {
                tabledFunctors ??= new HashSet<int>();
                foreach (var (n, a) in tableSpecs)
                {
                    int fid = FunctorTable.Intern(AtomTable.Intern(n, permanent: true).Id, a);
                    tabledFunctors.Add(fid);
                    // ADR-077: one that is dynamic keeps its clauses in the
                    // store, under its kept name, which is the dynamic one.
                    int key = ownsDynamics && !PrologEngine.IsGlobalHookFunctor(fid)
                        ? PrologEngine.MangleFunctor(moduleName, fid) : fid;
                    if (!E._dynStore.IsDynamic(key)) continue;
                    int kept = TableSpace.KeptFunctor(fid);
                    int keptKey = key != fid ? PrologEngine.MangleFunctor(moduleName, kept) : kept;
                    E.KeepDynamicTabled(key, keptKey, kept);
                    if (declaredDynamic is not null)
                        for (int i = 0; i < declaredDynamic.Count; i++)
                            if (declaredDynamic[i].Key == key)
                                declaredDynamic[i] = (keptKey, kept, declaredDynamic[i].Qualifier);
                    if (pendingMultifile?.Contains(fid) == true) pendingMultifile.Add(kept);
                    if (pendingMultifileKeys is not null)
                        for (int i = 0; i < pendingMultifileKeys.Count; i++)
                            if (pendingMultifileKeys[i].Key == key)
                                pendingMultifileKeys[i] = (pendingMultifileKeys[i].Owner, keptKey);
                }
            }
            else if (body is CompoundTerm { Functor: "$native_decls", Args: [StringTerm cText, ..] } unclosed)
            {
                // ADR-022 — a captured `:- c` region. Accumulate its raw C text
                // (in source order) for the symbol table the block transform uses.
                (nativeDecls ??= new System.Text.StringBuilder()).Append(cText.Content).Append('\n');
                if (unclosed.Args.Length == 2)
                    E.Warn("warning: " + Shumway.Compiler.Parsing.ClauseReader.UnclosedNativeSection);
            }
            else if (body is CompoundTerm { Functor: "initialization", Args.Length: 1 } initDir)
            {
                // ISO/SWI `:- initialization(Goal)` (the fx 1150 operator also
                // admits the paren-less `:- initialization main.`). The goal
                // runs after this consult commits — SWI load-time semantics —
                // see the execution loop at the end of this method.
                (initializationGoals ??= new List<Term>()).Add(initDir.Args[0]);
            }
            else if (body is CompoundTerm { Functor: "set_prolog_flag", Args.Length: 2 } spf)
            {
                // Set now, so the rest of this consult sees it, and as the
                // runtime builtin sets it: an unknown flag or a value outside
                // its domain is reported as any directive that raises, and the
                // load goes on. The reader has applied double_quotes and
                // arity_compat to its own lexing already.
                SetFlagFromDirective(spf);
            }
            else if (Shumway.Compiler.Modes.ModeDirectiveParser.TryParseAll(
                body, out var modeDecls, out string? modeError))
            {
                // TryParseAll accepts both the single-spec form and the
                // classic DEC-10/Quintus ','-chain (`:- mode f(+,-), g(+).`).
                if (modeError is not null)
                    throw new InvalidOperationException(modeError);
                pendingModes ??= new Dictionary<int, List<Shumway.Compiler.Modes.ModeDeclaration>>();
                foreach (var modeDecl in modeDecls!)
                {
                    if (!pendingModes.TryGetValue(modeDecl.FunctorId, out var declList))
                    {
                        declList = new List<Shumway.Compiler.Modes.ModeDeclaration>();
                        pendingModes[modeDecl.FunctorId] = declList;
                    }
                    declList.Add(modeDecl);
                }
            }
            else if (body is CompoundTerm { Functor: "use_module", Args.Length: 1 } umDir)
            {
                // `:- use_module(library(Name))` / `:- use_module(File)` —
                // executed inline at consult time so a library's predicates
                // (and operators, already handled at parse time for the
                // constraint libs) are available to the rest of this consult
                // and to later queries. Scryer/Trealla programs import their
                // stdlib this way; without this the directive was silently
                // dropped and the imports never loaded.
                string? src = E.ExecuteUseModuleDirective(umDir.Args[0]);
                RecordLibraryLoad(umDir.Args[0], src, filter: null);
            }
            else if (body is CompoundTerm { Functor: "use_module", Args.Length: 2 } umDir2)
            {
                // `:- use_module(Spec, ImportList)` — load the module, then import
                // only the selected predicate indicators (ADR-038). The list is
                // read first, so a malformed one loads nothing.
                var filter = DirectiveImportList("use_module/2", umDir2.Args[1]);
                string? src = E.ExecuteUseModuleDirective(umDir2.Args[0]);
                RecordLibraryLoad(umDir2.Args[0], src, filter);
            }
            else if (body is CompoundTerm { Functor: "ensure_loaded",
                         Args: [CompoundTerm { Functor: "library", Args.Length: 1 } elLib] })
            {
                // `:- ensure_loaded(library(Name))` is `:- use_module(library(Name))`,
                // as on the reference systems: the library's exports are imported
                // where the directive stands. A file name stays a goal below.
                string? src = E.ExecuteUseModuleDirective(elLib);
                RecordLibraryLoad(elLib, src, filter: null);
            }
            else if (body is CompoundTerm { Functor: "ensure_loaded",
                         Args: [CompoundTerm { Functor: "bundle", Args: [AtomTerm elBundle] }] })
            {
                // ADR-075: attaches the library, so that this file's calls
                // into it resolve when they run. Recorded on the module for
                // the linker (decision 3).
                E.AttachBundleByName(elBundle.Name);
                if (!(pendingAttachedLibraries ??= new()).Contains(elBundle.Name))
                    pendingAttachedLibraries.Add(elBundle.Name);
            }
            else
            {
                // A directive that matched none of the branches above is
                // either a declaration handled elsewhere (op/3 applied at
                // parse time by ClauseReader; char_conversion; include —
                // expanded earlier) or a plain goal.
                string dirName = body switch
                {
                    AtomTerm dirAtom => dirAtom.Name,
                    CompoundTerm dirComp => dirComp.Functor,
                    _ => "",
                };
                bool recognisedDeclaration = dirName.Length == 0
                    || ShmoCompiler.RecognizedDirectives.Contains(dirName)
                    || ShmoCompiler.SilentlyIgnoredDirectives.Contains(dirName);

                if (ShmoCompiler.RefusedArithmeticOption(body) is { } refused)
                    E.Warn("error: " + refused);
                // What consult/1 and reconsult/1 load as the program runs is
                // read as Arity's interpreter reads it: a goal runs where it
                // stands (ADR-040). The program's own text is the compiler's,
                // which takes no goal.
                else if (E._flags.ArityCompat && !intoDatabase)
                {
                    // Arity sources carry directives (extrn, ...) with no
                    // Shumway meaning; warn + skip rather than run them as
                    // goals, which could collide with a real builtin name.
                    if (!recognisedDeclaration)
                        E.Warn(
                            $"warning: unknown directive '{dirName}' ignored (arity_compat)");
                }
                else if (!recognisedDeclaration)
                {
                    // ISO §7.4.2: a directive that is no declaration is a goal
                    // run while the file loads, where it stands: a stop. The
                    // text above it commits first, and the reading goes on
                    // once it ran. A query does not run mid-scan, which leaves
                    // the scan's state as it is. A goal that fails or raises
                    // is reported and the load goes on; halt/0-1 ends it.
                    segmentItems--;
                    segmentGoal = body;
                    break;
                }
                // A recognised declaration reaching here (op/3, char_conversion,
                // …) is already handled at its own site — nothing to do.
            }
        }

        // A stop with nothing read since the last one commits nothing: its
        // goal runs on the program as it stands. A file's first segment
        // commits at its end, empty or not, as a load always did.
        if (segmentItems == 0 && (segmentGoal is not null || segmentCondition is not null || commits > 0))
        {
            if (deferralOnlyReopened) E.DropDeferredLoad(E._consultDepth);
            else if (E.DefersLoad(E._consultDepth)) E.EndDeferredLoad(E._consultDepth, adopt: true);
            deferralOnlyReopened = false;
            goto runStop;
        }
        deferralOnlyReopened = false;
        // A later segment changes the program again: what the setup of the
        // goal before it cached is stale.
        if (commits > 0 && !E.DefersLoad(E._consultDepth))
        {
            E._staticLink = null;
            E.InvalidatePersistent();
        }

        // Before any clause is stored: a multifile predicate takes those of a
        // text that is refused otherwise. Text that adds to a module has the
        // module's declarations too.
        ModuleManifest? addsTo = moduleCommitted
            || !(moduleDirectiveSeen || (moduleName != PrologEngine.DefaultModuleName && !intoModule))
            ? E._modules.GetValueOrDefault(moduleName) : null;
        // ADR-059 (Arity amendment): the public predicates this text has
        // clauses for, which are its own where the prelude has the name.
        HashSet<int>? replaces = null;
        if (E._flags.ArityCompat && !preludeSource && !librarySource)
        {
            replaces = new HashSet<int>();
            foreach (var c in clauses)
                if (c.Kind != ClauseKind.Directive && HeadFunctorIdOf(c) is int head && publics.Contains(head))
                    replaces.Add(head);
        }
        bool DeclaredMultifile(int fid) =>
            (addsTo is not null && PrologEngine.DeclaresMultifile(addsTo, moduleName, fid))
            || (pendingMultifileKeys is not null
                && (pendingMultifileKeys.Contains((moduleName, fid))
                    || (ownsDynamics && pendingMultifileKeys.Contains(
                        (moduleName, PrologEngine.MangleFunctor(moduleName, fid))))));
        if (moduleName == PrologEngine.DefaultModuleName) E.KeepOwnOverLinked(publics, DeclaredMultifile);
        E.RefuseSecondPublicOwner(moduleName, publics, DeclaredMultifile,
            replaces is null ? null : replaces.Contains);

        // Discontiguous enforcement: clauses for a given
        // functor must appear contiguously in source unless the
        // functor is declared :- discontiguous. We walk the just-read
        // clauses in source order, tracking which functors have been
        // "closed" (another functor's clauses started after them),
        // and throw if a closed functor is revisited without a
        // discontiguous declaration.
        // ADR-024 — generic-term interop. The Arity term-interface predicates
        // (reftype_term, fill_par, …) are recognized by name and provided as
        // builtins; their prlg_ifce.pl source clauses (which use the reftype-struct
        // tier — `->`, `..`, getargp, newreftype — that we deliberately do not
        // compile) are dropped here, before the native transform sees their blocks.
        // Also drops a public or dynamic definition of a builtin, with a warning
        // (ADR-059, Arity amendment). Gated on arity_compat so a non-Arity
        // program defining one of these names is unaffected.
        if (E._flags.ArityCompat)
        {
            // ADR-040 (Arity amendment): the predicates of the dialect
            // come with the flag, as if the text had asked for the library.
            if (!preludeSource && !librarySource)
            {
                Term arityLibrary = new CompoundTerm("library", new Term[] { new AtomTerm(LibraryBundles.Arity) });
                RecordLibraryLoad(arityLibrary, E.ExecuteUseModuleDirective(arityLibrary), filter: null);
                // A name the program defines public or dynamic is the program's:
                // neither what user imports already nor what this text is
                // about to import holds it.
                E.KeepProgramNamesFromArityLibrary(publics);
                if (pendingImports is not null)
                {
                    List<int>? programs = null;
                    foreach (var (fid, provider) in pendingImports)
                        if (provider == LibraryBundles.Arity && E.ProgramKeepsArityName(fid, publics))
                            (programs ??= new List<int>()).Add(fid);
                    if (programs is not null)
                        foreach (int fid in programs) pendingImports.Remove(fid);
                }
            }
            var droppedBuiltins = new List<(string Name, int Arity)>();
            clauses = ReftypeInterface.DropInterfaceClauses(clauses,
                (name, arity) =>
                {
                    int fid = FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
                    // A refused declaration still says the name is not the module's own.
                    return !publics.Contains(fid) && !E._dynStore.IsDynamic(fid)
                        && refusedDeclarations?.Contains(fid) != true;
                },
                droppedBuiltins);
            foreach (var (name, arity) in droppedBuiltins)
            {
                if (refusedDeclarations?.Contains(
                        FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity)) != true)
                    E.Warn(
                        $"warning: redefinition of builtin {name}/{arity} ignored (arity_compat)");
                // Nothing of the file's is left under the name.
                publics.Remove(FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity));
            }
        }

        // A clause whose head is a procedure of the processor: a control
        // connective (`a,b.` reads as a clause for ','/2, which the compiler
        // lowers inline — the stored clause could never be dispatched), or —
        // in the global module — a builtin or prelude predicate (ISO 7.5.2:
        // all built-in predicates are static; `write(hello).` in a plain
        // file used to shadow write/1 silently and leave the engine mute).
        // assertz/1 already refuses all of these (permission_error,
        // §8.9.2.3); consult reports the same and drops the clause, loading
        // on. The prelude and the libraries are exempt — they define these
        // predicates through this very pipeline — and a named module's
        // clause is an ADR-008 local shadow, which stays legal.
        clauses = DropProtectedHeads(clauses,
            preludeSource ? HeadContext.Prelude
            : moduleName != PrologEngine.DefaultModuleName ? HeadContext.Module
            : librarySource ? HeadContext.GlobalLibrary
            : HeadContext.GlobalProgram);

        // ADR-059 (Arity amendment): what a program under
        // arity_compat defines public or dynamic under a name of the prelude
        // is the program's, for every caller.
        if (E._flags.ArityCompat && !preludeSource && !librarySource)
            foreach (var c in clauses)
            {
                if (c.Kind == ClauseKind.Directive) continue;
                int headFid = HeadFunctorIdOf(c);
                if (E._preludeFunctors.Contains(headFid)
                    && (publics.Contains(headFid) || E._dynStore.IsDynamic(headFid)))
                    E.NoteReplacedByProgram(headFid);
            }

        // In-file term_expansion hooks defined this consult: their unexpanded
        // clauses (a grammar operator like clpz's `++>`, all sharing one head
        // functor) look discontiguous now but become their real, contiguous heads
        // after the re-expansion pass. Defer the contiguity check to then.
        // (Only the boolean is computed here — clause indices for the order
        // guard are assigned later, at the guard site, because the list is
        // still mutated between here and there: native transform, dynamic-head
        // routing, tabled transform all replace/remove entries.)
        bool inFileHooks = false;
        foreach (var c0 in clauses)
            if (IsHookClauseHead(c0)) { inFileHooks = true; break; }
        if (!inFileHooks)
            ValidateContiguity(clauses, pendingDiscontiguous, pendingMultifile);

        // ADR-022 — embedded native-code wiring. Rewrite each captured
        // `$native_goal(RawText)` body goal into a portable `'$native_run'('$nb$…',
        // Vars)` dispatch and register the analysed block in this engine's block
        // table, using the C symbol table parsed from the accumulated `:- c`
        // regions. Runs before the dynamic-clause routing below: a `:- dynamic` /
        // `:- visible` predicate whose source clauses use native code must have its
        // blocks transformed too (declaring a predicate dynamic is about
        // assert/retract, not about whether its source clauses can compile) — the
        // routing then moves the rewritten clause (carrying `$native_run`) into the
        // runtime store, where it runs the block exactly as a static clause does.
        // A region of a file with no block still declares: a global it defines
        // is the program's, which an extern elsewhere names (ADR-022). A
        // bundle registers every module's regions the same way.
        if (nativeDecls is not null && !NativeTransform.HasNativeBlock(clauses))
            E.RegisterNativePrototypes(Shumway.Compiler.NativeC.CParser.ParseDeclarations(nativeDecls.ToString()));
        // An unsupported block raises a consult error (never silently inert).
        if (NativeTransform.HasNativeBlock(clauses))
        {
            E.CheckNativeCode(E._currentLoadModule ?? PrologEngine.DefaultModuleName);
            var cDecls = nativeDecls is null
                ? new List<Shumway.Compiler.NativeC.CDecl>()
                : Shumway.Compiler.NativeC.CParser.ParseDeclarations(nativeDecls.ToString());
            // ADR-024 — register a term slot for every `reftype` global in the
            // `:- c` regions (par1ref…, or the program's own). `&name` / `name` in a
            // native block resolves to this slot's cursor.
            E.RegisterReftypeGlobals(cDecls);
            // ADR-024 — keep the prototypes/typedefs so a P/Invoke `:- native` call
            // can derive its native marshalling signature at query time.
            E.RegisterNativePrototypes(cDecls);
            string prefix = "$nb$" + (E._nativeBlockConsultSeq++) + "$";
            clauses = NativeTransform.Apply(clauses, cDecls, E.ResolveNativeInterop,
                (name, vars, stmts, scalars, _) => E.AddNativeBlock(name, vars, stmts, scalars), prefix,
                E.IsNativeFunctionName);
        }

        if (intoDatabase && moduleName == PrologEngine.DefaultModuleName)
            DeclareDatabasePredicates(clauses, tabledFunctors);

        // What this segment mentions: its clauses' heads and its dynamic
        // declarations (Arity's text knows only clauses).
        var segmentMentions = new HashSet<int>();
        foreach (var c0 in clauses)
            if (c0.Kind != ClauseKind.Directive) segmentMentions.Add(HeadFunctorIdOf(c0));
        if (declaredDynamic is not null && !E._flags.ArityCompat)
            foreach (var (_, dfid, qualifier) in declaredDynamic)
                if (qualifier is null) segmentMentions.Add(dfid);

        // A named module's clauses routed while a query runs, for the running
        // engines' chains: they compile in the module's context, which knows
        // this text's predicates once the text is committed.
        List<(int Key, Clause Clause)>? chainedAfterCommit = null;
        // Source-declared clauses for dynamic predicates: route
        // them to the runtime _dynamicClauses store so retract / assertz
        // see them just like runtime-asserted clauses do. Without this
        // routing, source-declared facts for a `:- dynamic foo/N.`
        // predicate would be invisible to retract/2 and clause/2.
        _multifileSource = preludeSource || librarySource ? null
            : ForeignSourceKey(moduleName,
                moduleDirectiveSeen || moduleName != PrologEngine.DefaultModuleName);
        if (E._dynStore.FunctorCount > 0)
        {
            // A multifile predicate accumulates clauses from several modules,
            // so the per-fid seed-module rewrite at query setup cannot work
            // (one module context would mis-mangle the other contributors'
            // module-local body calls — clpfd's verify_attributes/4 clauses
            // rewritten under clpr's context left clpfd_in_dom unmangled).
            // Instead, a multifile clause is rewritten here, under its origin
            // module's context, and stored pre-mangled; query setup then uses
            // the pass-through default context for the fid (no seed module).
            ModuleRewrite.Context? multifileCtx = null;
            ModuleRewrite.Context MultifileCtx()
                => multifileCtx ??= E.NewRewriteContext(
                    moduleName,
                    ComputeConsultLocalFunctors(WithClausesAbove(clauses), publics),
                    ConsultImports(), ownsDynamics, scopesOperators: isExportQualified);

            // Reconsult: the predicates this source defines are replaced, not
            // extended. Done here rather than by scanning the text first,
            // because the heads are only knowable once the source's own
            // directives have run — a file that opens with
            // `:- use_module(library(clpfd))` cannot be parsed at all until
            // that directive has put `ins` and `#=` in the operator table.
            // (An explicit `:- module` file already replaces its previous load;
            // this is what makes a module-less buffer behave the same way.)
            // A multifile predicate loses only the clauses this source gave it,
            // on a module file's reload as on a reconsult.
            if (commits == 0 && (reconsult || moduleDirectiveSeen || moduleName != PrologEngine.DefaultModuleName))
                WithdrawMultifileClauses(_multifileSource);
            if (reconsult)
            {
                // HeadFunctorIdOf, not TryExtractHead: a DCG rule's real head
                // is the translated one (g//0 defines g/2), and TryExtractHead
                // read the whole rule as '-->'/2 — which abolished nothing, so
                // reloading a grammar buffer duplicated its rules.
                // A predicate is replaced at its first mention in the file;
                // one an earlier segment mentioned is extended.
                var redefined = new HashSet<int>(segmentMentions);
                if (pendingMultifile is not null) redefined.ExceptWith(pendingMultifile);
                redefined.ExceptWith(headsAbove);
                // ADR-077: a tabled predicate's clauses are under its kept
                // name, and go with it; the load gives again the clause that
                // calls the evaluation.
                if (E.Tables.Declared.Count > 0)
                    foreach (int fid in segmentMentions)
                        if (redefined.Contains(fid) && E.Tables.Declared.Contains(fid))
                        {
                            redefined.Add(TableSpace.KeptFunctor(fid));
                            E.Tables.Driven.Remove((moduleName, fid));
                        }
                // A `:- dynamic` in this source has already run; abolishing
                // would undo the declaration the file just made and route
                // its own clauses as static. Only the clauses go — including
                // whatever was asserted since the last load, which is what
                // reloading a file means. A predicate only an assert made
                // dynamic is the file's to define (Arity's reconsult keeps
                // every dynamic predicate dynamic).
                var wereDynamic = new List<int>();
                foreach (int fid in redefined)
                {
                    int key = ownsDynamics ? PrologEngine.MangleFunctor(moduleName, fid) : fid;
                    if (!E._dynStore.IsDynamic(key)) continue;
                    if (!E._flags.ArityCompat && !E._dynamicDeclaringModule.ContainsKey(key)) continue;
                    wereDynamic.Add(key);
                    if (E.MayHaveStaticClauses(fid)) (staticTurnedDynamic ??= new()).Add(fid);
                }
                AbolishPredicatesInModule(moduleName, redefined, new HashSet<int>(wereDynamic));
                foreach (int key in wereDynamic) E._dynStore.MarkDynamic(key);
            }

            // A consult adds clauses: a predicate this source declares dynamic
            // keeps the static clauses an earlier load gave it, as its first.
            // A load that replaces (reconsult, a module) has abolished them.
            // A file loaded into a module adds to it as one of user does.
            if (declaredDynamic is not null && !reconsult && !moduleDirectiveSeen
                && (moduleName == PrologEngine.DefaultModuleName || intoModule))
                MoveStaticClausesToDynamic(declaredDynamic, moduleName, MultifileCtx,
                    ref staticTurnedDynamic);
            // A declaration written for another module (`:- dynamic m:p/1`)
            // keeps the static clauses that module has for it, the same way.
            if (declaredDynamic is not null)
                foreach (var (_, _, qualifier) in declaredDynamic)
                    if (qualifier is not null && qualifier != moduleName
                        && (turnedElsewhere is null || !turnedElsewhere.ContainsKey(qualifier)))
                    {
                        HashSet<int>? turned = null;
                        MoveStaticClausesToDynamic(declaredDynamic, qualifier, MultifileCtx, ref turned, named: true);
                        (turnedElsewhere ??= new())[qualifier] = turned ?? new HashSet<int>();
                    }

            // ADR-077: a tabled predicate that is dynamic keeps its clauses
            // in the store under its kept name, which is the dynamic one; its
            // own name is the clause that calls the evaluation.
            if (tabledFunctors is { Count: > 0 })
            {
                E.Tables.Declared.UnionWith(tabledFunctors);
                foreach (int fid in tabledFunctors) E.Tables.DeclaredIn.Add((moduleName, fid));
            }
            if (E.Tables.DeclaredIn.Count > 0)
                foreach (int fid in TabledIn(moduleName))
                {
                    bool own = ownsDynamics && !PrologEngine.IsGlobalHookFunctor(fid);
                    int key = own ? PrologEngine.MangleFunctor(moduleName, fid) : fid;
                    int kept = TableSpace.KeptFunctor(fid);
                    int keptKey = own ? PrologEngine.MangleFunctor(moduleName, kept) : kept;
                    if (E.Tables.KeptDynamics.Contains(keptKey)) (tabledDynamic ??= new HashSet<int>()).Add(fid);
                }

            var keptClauses = new List<Clause>(clauses.Count);
            _dynRoutedThisConsult = null;
            foreach (var c0 in clauses)
            {
                var c = c0;
                // A DCG rule's real head is the translated one (f//2 -> f/4):
                // route by it, or a grammar rule for a dynamic predicate
                // compiles into an invisible static twin. The translation is
                // used only when it routes dynamic — the static path keeps the
                // original rule for the compiler's own (flag-aware) transform.
                if (c.Kind == ClauseKind.DcgRule)
                {
                    var dcgT = Shumway.Compiler.Parsing.DcgTransform.Apply(
                        new[] { c }, failFast: !E._flags.DebugCodegen);
                    if (dcgT.Count == 1 && dcgT[0].Kind != ClauseKind.DcgRule)
                        c = dcgT[0];
                }
                // A single-sided rule of a dynamic predicate stays a clause of
                // the text, compiled with the error of no matching rule after
                // the last one: the predicate takes no asserted clause.
                if (c.Term is CompoundTerm { Functor: "=>", Args.Length: 2 }
                    && TabledHeadOf(c.Kind, c.Term, out Term? ruleHead, out _)
                    && ruleHead is AtomTerm or CompoundTerm)
                {
                    int ruleFid = FunctorTable.Intern(AtomTable.Intern(
                        ruleHead is CompoundTerm rc ? rc.Functor : ((AtomTerm)ruleHead).Name, permanent: true).Id,
                        ruleHead is CompoundTerm ra ? ra.Args.Length : 0);
                    int ruleKey = ownsDynamics && !PrologEngine.IsGlobalHookFunctor(ruleFid)
                        ? PrologEngine.MangleFunctor(moduleName, ruleFid) : ruleFid;
                    if (E._dynStore.IsDynamic(ruleKey)) E.SingleSidedDynamics.Add(ruleKey);
                }
                if (PrologEngine.TryExtractHead(c, out string n, out int a))
                {
                    int fid = FunctorTable.Intern(
                        AtomTable.Intern(n, permanent: true).Id, a);
                    // ADR-077: a clause of a tabled predicate that is dynamic
                    // is a clause of its kept name.
                    if (tabledDynamic is not null && tabledDynamic.Contains(fid) && c.Kind != ClauseKind.DcgRule)
                    {
                        n = GeneratedNames.TableBase + n;
                        c = new Clause(c.Kind, WithHead(c.Term, n), c.Position);
                        fid = TableSpace.KeptFunctor(fid);
                    }
                    if (E.IsDeclaredOnlyHook(fid))
                    {
                        // A hook clause from a source takes the static pipeline,
                        // so the empty declaration made for it gives way.
                        E._dynStore.UnmarkDynamic(fid);
                        E._dynStore.RemoveSlot(fid);
                    }
                    // The store key: another module's for a clause written
                    // `M:Head`, this module's own name when it owns its
                    // dynamics, the bare functor otherwise.
                    string owner = moduleName;
                    int key;
                    if (foreignDynamic is not null && foreignDynamic.TryGetValue(c0, out var foreign))
                        (key, owner) = foreign;
                    else
                        key = ownsDynamics && !PrologEngine.IsGlobalHookFunctor(fid)
                            ? PrologEngine.MangleFunctor(moduleName, fid)
                            : fid;
                    if (E._dynStore.IsDynamic(key))
                    {
                        bool isMultifile = pendingMultifile?.Contains(fid) == true;
                        int at = StoreDynamicClause(c, key, owner, isMultifile,
                            MultifileCtx, insertAt: -1, ownsDynamics: key != fid,
                            foreign: owner != moduleName);
                        // In-file goal_expansion applies to this clause too —
                        // recorded for the post-commit re-expansion pass, with
                        // the position hooks are numbered against (the count of
                        // kept clauses before it, since guard indices are
                        // assigned over the final kept list).
                        (_dynRoutedThisConsult ??= new()).Add((key, at, keptClauses.Count));
                        // Mid-query consult (consult/1 from a live query): the
                        // clause is already in E._dynStore.Slots (above), so
                        // clause/2 — which reads the live store — sees it in the
                        // same query; direct-call dispatch picks it up on the
                        // next query's clean recompile of the predicate.
                        //
                        // do not patch the live dispatch in place at
                        // this site. AppendDynamicClauseIncremental extends the
                        // dynamic predicate's compiled chain, and for a predicate
                        // whose dispatch lives in the persistent code region
                        // (the common case, since Logtalk's internal `$lgt_*`
                        // tables are declared dynamic and compiled into the
                        // persistent buffer) that means writing
                        // into shared bytecode the running query is executing
                        // from. Under a heavy multi-file consult (loading
                        // Logtalk's `random` / `basic_types` libraries) the
                        // resulting chain becomes inconsistent — a dispatch jumps
                        // into the middle of an unrelated instruction ("reserved
                        // invalid opcode / Opcode 0xCF — bytecode corruption").
                        // Deferring to a clean next-query rebuild is both correct
                        // (clause/2 gives same-query visibility; the store is the
                        // source of truth) and the design mature engines use.
                        // Runtime assertz/asserta (the tested in-place path) is a
                        // different call site and is unaffected.
                        // Mid-query consult (consult/1 from a live query): push
                        // the clause into the live dispatch so a later call in a
                        // subsequent sub-query sees it. Logtalk's runtime init
                        // depends on this — each built-in entity's compiled code
                        // is consulted (its `$lgt_current_protocol_` /
                        // `$lgt_current_object_` registrations are generated
                        // dynamic facts), and a later entity's compilation
                        // direct-calls those registrations; without the in-place
                        // extend they are invisible and the load fails
                        // (core_messages: permission_error / unknown protocol).
                        // AppendDynamicClauseIncremental self-guards against a
                        // stale chain (see DynChainAddressesStale) so
                        // the heavy-load corruption that motivated skipping this
                        // is prevented at the write sites, not by dropping the
                        // extend.
                        if (E._liveConsultEngine is { } le)
                        {
                            if (owner == PrologEngine.DefaultModuleName)
                                E.AppendDynamicClauseIncremental(le, key, E._dynStore[key][at]);
                            else (chainedAfterCommit ??= new()).Add((key, E._dynStore[key][at]));
                        }
                        continue;
                    }
                }
                keptClauses.Add(c0);
            }
            clauses = keptClauses;
        }

        // A named module's import table is the one this consult builds: its
        // manifest is replaced at the commit, not extended. A later segment
        // adds to the table the first one committed.
        IReadOnlyDictionary<int, string> ConsultImports()
        {
            if (!moduleCommitted
                || !(moduleDirectiveSeen || (moduleName != PrologEngine.DefaultModuleName && !intoModule))
                || !E._modules.TryGetValue(moduleName, out var built))
                return pendingImports ?? (IReadOnlyDictionary<int, string>)new Dictionary<int, string>();
            if (pendingImports is null) return built.Imports;
            var all = new Dictionary<int, string>(built.Imports);
            foreach (var (fid, src) in pendingImports) all[fid] = src;
            return all;
        }

        // The clauses of this segment and of the file's earlier ones.
        List<Clause> WithClausesAbove(List<Clause> segment)
        {
            if (clausesAbove.Count == 0) return segment;
            var all = new List<Clause>(clausesAbove.Count + segment.Count);
            all.AddRange(clausesAbove);
            all.AddRange(segment);
            return all;
        }

        // ADR-038 §4: a library the engine served from a dialect shim that
        // defines predicates without a module (library('$project_atts'))
        // gives nothing to import, but this module still needs it: a bundle
        // compiled from the module loads it again only if it is a dependency.
        void RecordLibraryLoad(Term spec, string? src, List<(string Name, int Arity)>? filter)
        {
            RecordImports(src, filter);
            if (src is not null
                || spec is not CompoundTerm { Functor: "library", Args: [AtomTerm { Name: var lib }] }
                || LibraryBundles.IsEngineLibrary(lib) || E.TryResolveLibrary(lib, out _)
                || !DialectRegistry.TryResolve(E.ActiveLibraryDialect, lib, out string shim, out _, out _)
                || shim.Length == 0)
                return;
            if (!(pendingImportedModules ??= new()).Contains(lib)) pendingImportedModules.Add(lib);
        }

        // ADR-038 — record the predicates this consult imported from an
        // export-qualified module `src`: each imported bare functor id maps to
        // `src`, so a call the module doesn't define locally resolves to
        // `src$name`. `filter == null` imports the module's whole export surface;
        // otherwise only the listed indicators — importing a non-exported name is
        // an error. `src == null` (legacy/baked/failed) contributes nothing.
        void RecordImports(string? src, List<(string Name, int Arity)>? filter)
        {
            if (src is null) return;
            if (!(pendingImportedModules ??= new()).Contains(src)) pendingImportedModules.Add(src);
            // ADR-046 — importing a module activates its exported operators
            // for the rest of this file (both use_module forms: the syntax
            // is a practical precondition for reading the importer at all,
            // so the filtered form does not filter ops — Scryer agrees).
            E.ApplyExportedOperators(src,
                liveReader?.CurrentOperators ?? E._operators);
            // A file that is loading (this one was loaded from it) offers what
            // its module/2 line lists.
            IReadOnlyCollection<int> offered =
                E.LoadingModule(src)?.Exports ?? E._modules[src].ExportFunctors;
            void Import(int fid)
            {
                string? provider = E.ExportProvider(src, fid);
                if (E.AwaitedOf(src, provider) is { } file)
                    (pendingAwaited ??= new()).Add((file, new AwaitedImport("", src, fid, provider)));
                if (provider is not null) (pendingImports ??= new()).TryAdd(fid, provider);
            }
            // First import of a name wins: a later use_module of a different module
            // exporting the same name does not silently steal it (C-linker / SWI
            // conflict semantics). TryAdd is a no-op if the name is already bound.
            // ExportProvider chases re-exports to the module that actually defines
            // the predicate, and returns null for a re-exported bare-global
            // (builtin/prelude) — those get no mapping, so the call falls through.
            if (filter is null)
            {
                foreach (int fid in offered) Import(fid);
                return;
            }
            foreach (var (n, a) in filter)
            {
                int fid = FunctorTable.Intern(AtomTable.Intern(n, permanent: true).Id, a);
                if (!offered.Contains(fid))
                    throw new InvalidOperationException(
                        $"module '{src}' does not export {n}/{a}");
                Import(fid);
            }
        }

        // ADR-077: the clauses of a tabled predicate go under its kept name
        // and a clause that calls the evaluation takes their place; negations
        // over a tabled goal are marked. After the dynamic routing: only the
        // static clauses are read.
        if (tabledFunctors is { Count: > 0 })
        {
            E.Tables.Declared.UnionWith(tabledFunctors);
            foreach (int fid in tabledFunctors) E.Tables.DeclaredIn.Add((moduleName, fid));
            // A text may declare again what the module has tabled.
            foreach (int fid in TabledIn(moduleName)) tabledFunctors.Add(fid);
        }
        if (E.Tables.Declared.Count > 0)
            clauses = TransformTabledPredicates(clauses, tabledFunctors ?? TabledIn(moduleName), moduleName,
                headsAbove, E.Tables.Declared, E.Tables.Driven, tabledFunctors);

        // implicit_dynamic pre-scan. When the flag is on
        // (the default), walk every clause body for a literal
        // `assertz(Head)` / `asserta(Head)` / `assert(Head)` call and
        // auto-add Head's functor to E._dynStore.Functors if it has no
        // static clauses and no other declaration. This mirrors the
        // SWI / SICStus / GNU behaviour where assertz on an undefined
        // predicate creates it as dynamic — but at *consult* time, not
        // at the first runtime assertz, so the linker sees the
        // predicate as dynamic and emits a real trampoline. The
        // runtime EnsureDynamic still gates the case where the
        // assertz target is computed at runtime (the head is a
        // variable bound after consult); for those, the dispatcher
        // would still raise undefined_procedure on the matching
        // call, but the assertz itself no longer raises permission
        // _error.
        if (E._flags.ImplicitDynamic)
            E.CollectImplicitDynamics(clauses, publics, ownsDynamics ? moduleName : null, pendingImports,
                seesUserImports: !isExportQualified && moduleName.Length > 0 && moduleName[0] != '$');

        // ADR-035 — the predicates the `:- disable_debug.` regions covered. The
        // module name is only settled now (the `:- module` directive may sit
        // anywhere in the file), and it is what decides how a local predicate's
        // name is mangled — so the fids are resolved here rather than inline.
        if (nonDebuggable is not null)
            E._nonDebuggableFunctors.UnionWith(
                ResolveNonDebuggableFids(nonDebuggable, moduleName));

        // In-file term_expansion / goal_expansion: a hook defined in this file must
        // apply to the file's own later clauses (SWI/Scryer order-sensitivity),
        // which the main loop could not do — the hook is not live until the
        // manifest commits below. Guard each hook clause with '$te_after'(index)
        // (index = its position among this consult's clauses) and re-expand the
        // committed clauses once, after the commit, when the hook is compiled. The
        // guard fires the hook only for clauses after its own definition during
        // that pass, and always (pos = -1) for every later consult.
        // The guard indices and the re-expansion metadata (first hook position,
        // whether goal_expansion hooks exist) are assigned here, over the final
        // clause list — the same indices the committed manifest slice and the
        // re-expansion pass use. Computing them earlier was a latent bug: the
        // list shrinks between (dynamic-head routing), shifting positions.
        int firstHookIndex = int.MaxValue;
        bool inFileGoalHooks = false;
        if (inFileHooks)
            for (int i = 0; i < clauses.Count; i++)
                if (IsHookClauseHead(clauses[i]))
                {
                    if (i < firstHookIndex) firstHookIndex = i;
                    Term hh = clauses[i].Kind == ClauseKind.Rule
                        && clauses[i].Term is CompoundTerm { Functor: ":-", Args: [var hcHead, _] }
                        ? hcHead : clauses[i].Term;
                    if (hh is CompoundTerm { Functor: "goal_expansion" }) inFileGoalHooks = true;
                    clauses[i] = GuardHookClause(clauses[i], i);
                }
        ModuleManifest committedManifest;
        ModuleManifest? replacedManifest = null;
        int consultBaseOffset;
        // Whether the commit only adds clauses: to a module that had some, or
        // a module's first load.
        bool addsOnly;
        // The predicates of the module's previous load that this load does
        // not define: they go.
        HashSet<int>? removedHeads = null;
        // The names its previous load made public and this one does not define
        // as public.
        List<int>? withdrawnPublics = null;
        // Those of its previous load, all of them.
        HashSet<int>? reloadedHeads = null;
        // In a goal: what the load imports into a module it adds to, where
        // the module imported the name from nowhere or elsewhere before.
        List<int>? newImports = null;
        HashSet<int>? reimports = null;
        List<int>? importedIntoUser = null;

        bool moduleSource = moduleDirectiveSeen || (moduleName != PrologEngine.DefaultModuleName && !intoModule);
        if (!moduleCommitted && moduleSource)
        {
            moduleCommitted = true;
            // Explicit module (or a per-file fallback module
            // from a source-carrying bundle entry): replace any previous
            // load of this module.
            HashSet<int>? previousHeads = null;
            if (E._modules.TryGetValue(moduleName, out var previousManifest))
            {
                previousHeads = new HashSet<int>();
                foreach (var c in previousManifest.Clauses)
                    if (c.Kind != ClauseKind.Directive) previousHeads.Add(HeadFunctorIdOf(c));
                reloadedHeads = new HashSet<int>(previousHeads);
            }
            var manifest = new ModuleManifest(moduleName);
            committedManifest = manifest;
            replacedManifest = previousManifest;
            consultBaseOffset = 0;
            addsOnly = previousManifest is null;
            // ADR-040 — dialect library definitions replaced by the engine's
            // own (Scryer's VM-native setup_call_cleanup family): dropped
            // before the manifest commits, so locals never include them and
            // every resolution — internal callers, importers — falls through
            // to Shumway's builtin of the same ISO contract.
            if (E.ActiveLibraryDialect == "scryer")
                clauses.RemoveAll(c => IsReplacedDialectDefinition(moduleName, c));
            manifest.Clauses.AddRange(clauses);
            manifest.PublicFunctors.UnionWith(publics);
            foreach (int fid in publics) E.NotePublicOwner(moduleName, fid);
            // ADR-040 — stamp the dialect this module is being loaded under (a
            // library pulled in under the swi/scryer dialect), for the runtime
            // dialect-sensitive builtin path.
            manifest.Dialect = E.ActiveLibraryDialect;
            if (manifest.Dialect is not null) E.NoteDialectedModule(manifest.Name);
            // ADR-038 — export-qualified module: record the importable surface and
            // this consult's imports.
            manifest.IsExportQualified = isExportQualified;
            manifest.OwnsDynamics = ownsDynamics;
            manifest.ExportFunctors.UnionWith(exports);
            if (pendingImports is not null)
                foreach (var (fid, src) in pendingImports) manifest.Imports[fid] = src;
            if (pendingImportedModules is not null)
                manifest.ImportedModules.AddRange(pendingImportedModules);
            if (pendingAttachedLibraries is not null)
                manifest.AttachedLibraries.AddRange(pendingAttachedLibraries);
            CommitDeclarations(manifest, moduleName, ownsDynamics, pendingDiscontiguous, pendingMultifileKeys);
            if (pendingModes is not null)
                foreach (var (fid, modes) in pendingModes) manifest.ModeDeclarations[fid] = modes;
            E._modules[moduleName] = manifest;
            E.NoteModuleCommitted(manifest, replacedManifest);
            // ADR-055: what other sources defined for this module stays,
            // except a predicate this module's own source now defines.
            {
                string ownSource = ForeignSourceKey(moduleName, isModuleSource: true);
                var own = new HashSet<int>();
                foreach (var c in manifest.Clauses)
                    if (c.Kind != ClauseKind.Directive) own.Add(HeadFunctorIdOf(c));
                foreach (var (fsrc, ftgt, fclause) in E._foreignClauses)
                    if (ftgt == moduleName && fsrc != ownSource)
                        manifest.Clauses.Add(fclause);
                DropForeignDefinitions(manifest, own, ownSource);
                if (previousHeads is not null)
                {
                    foreach (var c in manifest.Clauses)
                        if (c.Kind != ClauseKind.Directive) previousHeads.Remove(HeadFunctorIdOf(c));
                    if (previousHeads.Count > 0) removedHeads = previousHeads;
                    foreach (int fid in previousManifest!.PublicFunctors)
                        if (!publics.Contains(fid) || previousHeads.Contains(fid))
                            (withdrawnPublics ??= new List<int>()).Add(fid);
                }
            }
            // Record where this module's source came from (the .pl being
            // consulted, or null for an embedded-string load) so the
            // separate-compilation tool can date its .shmo for incremental rebuilds.
            E._moduleSourceFile[moduleName] = file?.Path;
            // Attribute this consult's collected operators to this module.
            E.SetOpCollectionModule(moduleName);
            // A bare-global public landing under an existing top-level import
            // stays unreachable bare (imports win) — tell the user (the
            // clpz-then-clpfd load order).
            E.WarnPublicShadowedByUserImports(moduleName, manifest);
            // SWI-style auto-import: a module file loaded directly (REPL
            // command line, consult/1, embedding ConsultFile/ConsultString —
            // not as a use_module dependency) imports its exports into `user`,
            // so they are callable bare right after loading.
            if (file is not null) file.Settled = true;   // user takes what is defined
            if (isExportQualified && E._useModuleLoadDepth == 0)
                importedIntoUser = E.ImportAllExportsIntoUser(moduleName, relink: false);
        }
        else
        {
            // Default user module: append. Multiple unrelated consults share
            // a single rolling 'user' module — matches the historic behaviour
            // from before the module system landed. A file loaded into a
            // module by M:consult(File) appends to that module the same way,
            // and so does a later segment of a module's own file.
            var existing = E._modules[moduleName];
            // ADR-055: a predicate a module gave user through user:Head is
            // redefined by this source defining it.
            if (E._foreignClauses.Count > 0)
            {
                var own = new HashSet<int>();
                foreach (var c in clauses)
                    if (c.Kind != ClauseKind.Directive) own.Add(HeadFunctorIdOf(c));
                DropForeignDefinitions(existing, own, ForeignSourceKey(moduleName, isModuleSource: moduleSource));
            }
            existing.NamedOnly = false;
            committedManifest = existing;
            consultBaseOffset = existing.Clauses.Count;
            addsOnly = true;
            existing.Clauses.AddRange(clauses);
            existing.PublicFunctors.UnionWith(publics);
            foreach (int fid in publics) E.NotePublicOwner(moduleName, fid);
            if (moduleSource)
            {
                if (pendingImports is not null)
                    foreach (var (fid, src) in pendingImports)
                        if (!existing.Imports.TryGetValue(fid, out var was) || was != src)
                        {
                            existing.Imports[fid] = src;
                            (newImports ??= new List<int>()).Add(fid);
                            if (was is not null) (reimports ??= new HashSet<int>()).Add(fid);
                        }
                // An export this segment defines comes into user as the first
                // segment's did: only a defined export is imported.
                if (file is not null) file.Settled = true;
                if (isExportQualified && E._useModuleLoadDepth == 0)
                    importedIntoUser = E.ImportAllExportsIntoUser(moduleName, relink: false);
            }
            // ADR-038 — a bare `user` program that use_module's an export-qualified
            // library still needs an import table so its calls resolve Source$p.
            // Recorded through the warning-emitting helper: a top-level import
            // hides same-named bare-global publics (clpfd + clpz coexistence).
            else if (pendingImports is not null)
            {
                Dictionary<int, string?>? importedBefore = null;
                if (E._liveConsultEngine is not null)
                    foreach (var (fid, _) in pendingImports)
                        (importedBefore ??= new Dictionary<int, string?>())[fid] =
                            existing.Imports.TryGetValue(fid, out var src) ? src : null;
                E.RecordUserImports(existing, pendingImports);
                if (importedBefore is not null)
                    foreach (var (fid, src) in importedBefore)
                        if (existing.Imports.TryGetValue(fid, out var now) && now != src)
                        {
                            (newImports ??= new List<int>()).Add(fid);
                            if (src is not null) (reimports ??= new HashSet<int>()).Add(fid);
                        }
            }
            if (pendingImportedModules is not null)
                foreach (string m in pendingImportedModules)
                    if (!existing.ImportedModules.Contains(m)) existing.ImportedModules.Add(m);
            if (pendingAttachedLibraries is not null)
                foreach (string lib in pendingAttachedLibraries)
                    if (!existing.AttachedLibraries.Contains(lib)) existing.AttachedLibraries.Add(lib);
            CommitDeclarations(existing, moduleName, ownsDynamics, pendingDiscontiguous, pendingMultifileKeys);
            if (pendingModes is not null)
                foreach (var (fid, modes) in pendingModes)
                {
                    // Append, not replace: a later consult declaring more
                    // modes for the same functor adds to what's there.
                    if (existing.ModeDeclarations.TryGetValue(fid, out var prior))
                        prior.AddRange(modes);
                    else
                        existing.ModeDeclarations[fid] = modes;
                }
        }

        if (pendingAwaited is not null)
            foreach (var (from, import) in pendingAwaited)
                from.Awaited.Add(import with { Importer = moduleName });
        // The last of the file's clauses are in: what the modules it loaded
        // imported from it, by its module/2 line, is known now.
        Dictionary<string, List<int>>? settledImports = null;
        if (file is { Module: not null })
        {
            if (segmentGoal is null && segmentCondition is null) settledImports = E.SettleAwaitedImports(file);
            else file.Settled = false;
        }

        // ADR-055: the clauses this source defined for other modules.
        Dictionary<string, HashSet<int>>? touched;
        Dictionary<string, int>? foreignAddedFrom;
        {
            bool fromModule = moduleDirectiveSeen || moduleName != PrologEngine.DefaultModuleName;
            touched = CommitForeignClauses(ForeignSourceKey(moduleName, fromModule),
                withdraw: commits == 0 && (fromModule || reconsult), foreignStatic,
                globalModuleProtected: !preludeSource && !librarySource, out foreignAddedFrom);
        }

        // A name the load made local to a module that resolved it elsewhere
        // before (an import, a library's predicate, a builtin, another
        // module's public one), that it imports into the module, or that it
        // withdrew and the module resolves elsewhere now: the module's code
        // that calls it calls what the next setup rewrites it to call.
        var shadow = new ShadowRelink(this);
        string? runningCodeError = null;
        shadow.Add(moduleName, consultBaseOffset, reloadedHeads, newImports, removedHeads);
        // And the callers that copied in a wrapper whose clauses changed.
        shadow.AddUnfoldedCallers(moduleName, clauses, null);
        if (touched is not null)
            foreach (var (target, fids) in touched) shadow.AddUnfoldedCallers(target, null, fids);
        if (metaTemplatesChanged is not null)
            shadow.AddMetaPredicateCallers(metaTemplatesChanged, moduleName, consultBaseOffset);
        if (newImports is not null && moduleName == PrologEngine.DefaultModuleName)
            shadow.AddUserImportsElsewhere(newImports, reimports);
        if (settledImports is not null)
            foreach (var (importer, fids) in settledImports)
            {
                shadow.Add(importer, E._modules[importer].Clauses.Count, null, fids, null);
                if (importer == PrologEngine.DefaultModuleName)
                    shadow.AddUserImportsElsewhere(fids, reimports: null);
            }
        // A module file loaded directly gave user its exports.
        if (importedIntoUser is not null) shadow.AddImportsIntoUser(importedIntoUser);
        if (foreignAddedFrom is not null)
            foreach (var (target, first) in foreignAddedFrom)
                shadow.Add(target, first, null, null, touched is not null && touched.TryGetValue(target, out var t) ? t : null);
        if (touched is not null)
            foreach (var (target, fids) in touched)
                if ((foreignAddedFrom is null || !foreignAddedFrom.ContainsKey(target))
                    && E._modules.TryGetValue(target, out var tm))
                    shadow.Add(target, tm.Clauses.Count, null, null, fids);

        // ADR-038 — record the module this consult defined so an enclosing
        // use_module(library(X)) learns which module X.pl actually declared.
        E._lastConsultedModuleName = moduleName;

        // The early-hook hidden module served only this consult — the real
        // commit above carries the hooks (guarded) and the helpers; drop it.
        if (earlyHooksActive && earlyHookModuleName is not null)
        {
            _earlyHookOpen = null;
            E._modules.Remove(earlyHookModuleName);
            E.DropStaticClauseCaches();
            E._hookIndexValid = false;
            E.InvalidatePersistent();
        }

        // Source clauses added to an already-cached dynamic predicate were
        // invalidated per FID as they were routed into the store (the
        // consult-borne InvalidateDynamicCache call above) — no wholesale
        // dynamic-cache clear needed.
        // New static clauses just landed in E._modules: HasPredicate and
        // predicate_property/2 must see them. A load that only added clauses
        // adds their heads; any other drops the set.
        if (addsOnly && E.StaticClauseEdits == editsBefore && pendingAttachedLibraries is null)
            E.StaticClausesAppended(committedManifest, consultBaseOffset);
        else if (pendingAttachedLibraries is null)
        {
            // The load edited this module, the one it took the name from,
            // and whatever others StaticClausesEdited was told of.
            E.StaticHeadsEdited(committedManifest);
            if (replacedManifest is not null) E.StaticHeadsEdited(replacedManifest);
            E._staticClausesByHead = null;
        }
        else
            E.DropStaticClauseCaches();
        E._hookIndexValid = false;   // hook discriminator index reads the same clauses

        // Consult-cache invalidation. A directive that runs as a goal (an
        // unrecognised `:- G`, e.g. `:- meta_predicate(...)`) or a nested
        // `:- use_module` consult can trigger a query setup during this consult —
        // and that setup caches the static rewrite + persistent link built from
        // the manifest as it stood then, before this consult filled it in above.
        // Without re-invalidating here, the directive / initialization goals below
        // and the next top-level query reuse that stale cache and see none of this
        // file's predicates (existence_error on a predicate that current_predicate
        // reports as defined). The start-of-consult InvalidatePersistent can't
        // cover it: the clauses land only now. In a goal too: a hook the goal's
        // consult ran is such a setup, and the query after the goal reads it.
        // A deferred load made no setup (a setup ends the deferral).
        bool deferred = E.DefersLoad(E._consultDepth);
        if (!deferred) E.InvalidatePersistent();

        // Mid-query consult (consult/1 from a live query): live-link the
        // just-added predicates into the running query's code space so a
        // later goal — in particular a runtime meta-call — in this query
        // can reach them. Startup consults (no live engine) skip this:
        // their predicates link at the next query setup as always.
        if (E._liveConsultEngine is { } liveEng)
        {
            // Dynamics first — a static clause's body may call one, and the
            // static link resolves such calls against the address map the
            // trampolines populate. A `:- dynamic`/`:- multifile` predicate
            // declared in this consult (Logtalk's hook predicates, e.g.
            // message_hook/4, declared then called before any clause is
            // added) needs a live trampoline so the call fails rather than
            // existence_errors.
            HashSet<Clause>? chainedLater = null;
            if (chainedAfterCommit is not null)
            {
                chainedLater = new HashSet<Clause>(ReferenceEqualityComparer.Instance);
                foreach (var (_, clause) in chainedAfterCommit) chainedLater.Add(clause);
            }
            E.EnsureLiveDynamicTrampolines(liveEng, later: chainedLater);
            // Statics next — `clauses` here is the static-only set (the
            // dynamic-head clauses were routed into _dynamicClauses above).
            if (clauses.Count > 0)
            {
                E.LinkConsultedStaticPredicatesLive(liveEng, clauses, moduleName);
                // Broadcast: a suspended outer engine (a nested
                // deferred-init query consulted this file) must also reach
                // the new predicates when it resumes — e.g. Logtalk's
                // arbitrary.lgt compile (outer engine) statically binds to
                // fast_random's tables consulted by an inner engine. Same
                // single-code-space alignment as the dynamic broadcast.
                if (E.OtherLiveEnginesByTable(liveEng) is { } others)
                    foreach (var other in others)
                    {
                        E.EnsureLiveDynamicTrampolines(other, later: chainedLater);
                        E.LinkConsultedStaticPredicatesLive(other, clauses, moduleName);
                    }
            }
            // A named module's clauses, now that their calls to the text's
            // own predicates have something to go to.
            if (chainedAfterCommit is not null)
                foreach (var (key, clause) in chainedAfterCommit)
                    E.AppendDynamicClauseIncremental(liveEng, key, clause);
            // The auto-import into user ran before these predicates linked:
            // the names user imports from this module take their addresses.
            E.LinkUserImportsFromLive(liveEng, moduleName);
            E.RefreshImportMapLive(liveEng);
            if (E.OtherLiveEnginesByTable(liveEng) is { } importers)
                foreach (var other in importers) E.RefreshImportMapLive(other);
            // And what the load did to predicates outside its own clauses:
            // what it gave another module or took from it (ADR-055), and what
            // a module's new load no longer defines.
            if (removedHeads is not null || touched is not null)
            {
                E.RelinkChangedDefinitionsLive(liveEng, moduleName, removedHeads, touched);
                if (E.OtherLiveEnginesByTable(liveEng) is { } others)
                    foreach (var other in others)
                        E.RelinkChangedDefinitionsLive(other, moduleName, removedHeads, touched);
            }
            if (withdrawnPublics is not null)
            {
                E.UnlinkWithdrawnPublicsLive(liveEng, withdrawnPublics);
                if (E.OtherLiveEnginesByTable(liveEng) is { } others)
                    foreach (var other in others) E.UnlinkWithdrawnPublicsLive(other, withdrawnPublics);
            }
            runningCodeError ??= shadow.LinkLive(liveEng);
        }

        // Evict any promoted Tier-1 IL for the predicates this consult just
        // (re)defined or extended. The global expansion hooks are the live case:
        // term_expansion/2 promoted during a big library's consult (dcgs crosses
        // the call threshold on its own ~50 clauses) kept serving the pre-append
        // IL, so a later library's hook clauses (atts' `:- attribute`) were
        // silently invisible. Cheap for the common never-promoted functor.
        // HeadFunctorIdOf, not TryExtractHead: a grammar rule defines g/2, not '-->'/2.
        // Under the bare name and the module's own: a caller compiled in the
        // module looked it up by the one, an importer by the other.
        var changedHeads = new HashSet<int>();
        void Evict(string module, int bare) => EvictLoaded(changedHeads, module, bare);
        foreach (var cl in clauses)
            if (cl.Kind != ClauseKind.Directive) Evict(moduleName, HeadFunctorIdOf(cl));
        // What the load removed, and what it gave or took from another module.
        if (removedHeads is not null)
            foreach (int bare in removedHeads) Evict(moduleName, bare);
        if (withdrawnPublics is not null)
            foreach (int bare in withdrawnPublics) Evict(moduleName, bare);
        if (touched is not null)
            foreach (var (target, fids) in touched)
                foreach (int bare in fids) Evict(target, bare);
        // A name the module imports now: code compiled when it named nothing,
        // or something else.
        if (pendingImports is not null)
            foreach (var (fid, _) in pendingImports) Evict(moduleName, fid);
        if (importedIntoUser is not null)
            foreach (int fid in importedIntoUser) Evict(PrologEngine.DefaultModuleName, fid);
        if (settledImports is not null)
            foreach (var (importer, fids) in settledImports)
                foreach (int fid in fids) Evict(importer, fid);
        // The callers of a name the load made local, and the dynamic ones.
        shadow.Evict(Evict);
        // A predicate this consult turned dynamic: what was compiled from its
        // static clauses goes too, under the bare name and the module's own.
        // Not among the heads the views are told of: its address still names
        // the static code, which a view does not promote again.
        if (staticTurnedDynamic is not null)
            foreach (int bare in staticTurnedDynamic)
                foreach (int fid in new[] { bare, PrologEngine.MangleFunctor(moduleName, bare) })
                    if (!changedHeads.Contains(fid))
                    {
                        E.InvalidateIlForFunctor(fid);
                        E.IlPromotion.StaticClausesChanged(fid);
                    }
        if (turnedElsewhere is not null)
            foreach (var (module, fids) in turnedElsewhere)
                foreach (int bare in fids)
                    foreach (int fid in new[] { bare, PrologEngine.MangleFunctor(module, bare) })
                    {
                        E.InvalidateIlForFunctor(fid);
                        E.IlPromotion.StaticClausesChanged(fid);
                    }
        FinishLiveRelink(changedHeads, runningCodeError);
        // Step 2 adopts a load that adds static clauses and links callers
        // again; the others lay the program out.
        if (deferred && staticTurnedDynamic is not null)
            E.NoteTurnedDynamic(E._consultDepth, moduleName, staticTurnedDynamic);
        if (deferred && turnedElsewhere is not null)
            foreach (var (module, fids) in turnedElsewhere)
                if (fids.Count > 0) E.NoteTurnedDynamic(E._consultDepth, module, fids);
        // And one a module's new load declares dynamic.
        if (deferred && removedHeads is not null)
            E.NoteTurnedDynamic(E._consultDepth, moduleName, removedHeads);
        if (deferred)
            E.EndDeferredLoad(E._consultDepth, adopt: metaTemplatesChanged is null
                && pendingAttachedLibraries is null && !earlyHooksActive);

        // The code the debugger's breakpoints were waiting for has just arrived. Bind them
        // before the initialization goals run — those goals are the program, and a breakpoint
        // bound after them is a breakpoint that never fires.
        E.RebindPendingBreakpoints();

        // In-file term_expansion / goal_expansion re-expansion. Now that this
        // file's hooks are committed and compilable — with all their in-file
        // dependencies present — apply them to the file's own clauses,
        // order-sensitively (the '$te_after' guard fires each hook only for
        // clauses after its definition). Runs before the directive /
        // initialization goals so they see the fully-expanded program.
        // Runs for nested library consults too (clpz, loaded via use_module,
        // defines and uses its own cis_leq/cis goal_expansion macros): a nested
        // library that defines and uses an in-file hook needs it applied to its
        // own clauses. The sub-queries this runs must not corrupt the outer
        // consult — see ReExpandInFileHooks for how it isolates that state.
        if (inFileHooks
            && ReExpandInFileHooks(committedManifest, consultBaseOffset, clauses.Count,
                pendingDiscontiguous, firstHookIndex, inFileGoalHooks,
                moduleName, pendingMultifile,
                () => E.NewRewriteContext(moduleName,
                    ComputeConsultLocalFunctors(WithClausesAbove(clauses), publics),
                    ConsultImports(), ownsDynamics, scopesOperators: isExportQualified))
                is { } rewrittenHeads)
        {
            // The pass replaced clauses the load had linked and evicted
            // compiled code for: a running goal links the predicates as they
            // are now, and the code compiled from the old clauses goes.
            string? rewriteError = null;
            var rewriteShadow = new ShadowRelink(this);
            rewriteShadow.Add(moduleName, consultBaseOffset, reloadedHeads, null, rewrittenHeads);
            rewriteShadow.AddUnfoldedCallers(moduleName, null, rewrittenHeads);
            if (E._liveConsultEngine is { } rewriteEng)
            {
                // With the rest of the file's predicates: one that calls a
                // name the pass defined calls the module's own.
                var relinked = new HashSet<int>(rewrittenHeads);
                for (int i = consultBaseOffset; i < committedManifest.Clauses.Count; i++)
                    if (committedManifest.Clauses[i].Kind != ClauseKind.Directive)
                        relinked.Add(HeadFunctorIdOf(committedManifest.Clauses[i]));
                E.RelinkChangedDefinitionsLive(rewriteEng, moduleName, relinked, null);
                if (E.OtherLiveEnginesByTable(rewriteEng) is { } others)
                    foreach (var other in others)
                        E.RelinkChangedDefinitionsLive(other, moduleName, relinked, null);
                rewriteError = rewriteShadow.LinkLive(rewriteEng);
            }
            var rewriteEvicted = new HashSet<int>();
            foreach (int bare in rewrittenHeads) EvictLoaded(rewriteEvicted, moduleName, bare);
            rewriteShadow.Evict((module, bare) => EvictLoaded(rewriteEvicted, module, bare));
            FinishLiveRelink(rewriteEvicted, rewriteError);
        }

        // A tabled predicate this segment extends: what a goal above tabled
        // from its earlier clauses is stale.
        bool tableExtended = false;
        if (tabledFunctors is not null)
            foreach (int fid in tabledFunctors)
                if (headsAbove.Contains(fid) && segmentMentions.Contains(fid)) { tableExtended = true; break; }
        commits++;
        headsAbove.UnionWith(segmentMentions);
        clausesAbove.AddRange(clauses);
        if (tableExtended)
            RunConsultGoal(new AtomTerm("abolish_all_tables"), "directive", "abolish_all_tables");

    runStop:
        // The stop's goal, or its condition, runs on what is committed; the
        // reading goes on as the load's start left it.
        if (segmentGoal is not null || segmentCondition is not null)
        {
            if (segmentGoal is not null)
            {
                Term goal = QualifyGoalForModule(segmentGoal, moduleName);
                RunConsultGoal(goal, "directive", DescribeDirective(goal));
            }
            else
            {
                Term condition = QualifyGoalForModule(segmentCondition!, moduleName);
                conditional.Resolve(RunConditionGoal(condition));
            }
            E.IlPromotion.PromotionsSuspended = true;
            editsBefore = E.StaticClauseEdits;
            E._skipCompileMergedCache = null;
            bool none = E._deferredLoads is null;
            deferralOnlyReopened = E.TryDeferLoad(E._consultDepth) && none;
            goto nextSegment;
        }

        // `:- initialization(Goal)` goals run once the file is loaded, in
        // source order (ISO 7.4.2.7).
        if (initializationGoals is not null)
            foreach (var g in initializationGoals)
                RunInitializationGoal(g, moduleName);

        // RESUME-boundary reconciliation: this consult (and any query
        // nested in it, one a goal started with the host API) may have mutated
        // dynamic predicates through other engines' views; before control
        // returns to the suspended caller, diff its dispatch view against
        // the store so no ghost clause (missed broadcast patch) survives
        // into its continuation. See ReconcileEngineDynamicView.
        if (E._liveConsultEngine is { } resumeEng)
            E.ReconcileEngineDynamicView(resumeEng);
    }

    // A `:- Goal` / `:- initialization(Goal)` in an export-qualified module runs
    // in that module's context, so a call to one of its module-local predicates
    // resolves (clpz's `:- initialization((generated_clauses(Cs), ...))` calls the
    // module-local generated_clauses/1). call('$mqual'(Module, Goal)) threads the
    // module through the meta-dispatch — the same mechanism a clause body's calls
    // get. The default `user` module needs no qualification (everything is bare).
    /// <summary>Records each template in a <c>:- meta_predicate</c> Spec — a
    /// single template, a <c>','</c>-conjunction of them, or a
    /// <c>Module:Template</c> (stored under the bare name: that is the form a
    /// <c>predicate_property/2</c> query resolves). A malformed element is
    /// skipped rather than failing the consult — the directive is advisory.
    /// <paramref name="changed"/> gets each functor whose callers now compile
    /// otherwise: its arguments' specification, or its declarers, changed.</summary>
    private void RecordMetaPredicateTemplates(Term spec, string moduleName, ref HashSet<int>? changed)
    {
        switch (spec)
        {
            case CompoundTerm { Functor: ",", Args.Length: 2 } conj:
                RecordMetaPredicateTemplates(conj.Args[0], moduleName, ref changed);
                RecordMetaPredicateTemplates(conj.Args[1], moduleName, ref changed);
                break;
            case CompoundTerm { Functor: ":", Args.Length: 2 } qual:
                RecordMetaPredicateTemplates(qual.Args[1],
                    qual.Args[0] is AtomTerm qm ? qm.Name : moduleName, ref changed);
                break;
            case CompoundTerm template:
            {
                int fid = FunctorTable.Intern(
                    AtomTable.Intern(template.Functor, permanent: true).Id,
                    template.Args.Length);
                bool differs = !E._metaPredicateTemplates.TryGetValue(fid, out var old)
                    || !SameArgSpec(ModuleRewrite.MetaArgSpecOfTemplate(old, system: false),
                        ModuleRewrite.MetaArgSpecOfTemplate(template, system: false));
                E._metaPredicateTemplates[fid] = template;
                // ADR-056: whose predicate the template describes.
                if (!E._metaPredicateDeclarers.TryGetValue(fid, out var declarers))
                    E._metaPredicateDeclarers[fid] = declarers = new HashSet<string>();
                if (declarers.Add(moduleName)) differs = true;
                if (differs) (changed ??= new HashSet<int>()).Add(fid);
                break;
            }
        }
    }

    private static bool SameArgSpec(int[]? a, int[]? b)
        => a is null ? b is null : b is not null && System.MemoryExtensions.SequenceEqual<int>(a, b);

    /// <summary>Consult with parse-error recovery (issue #109): a clause that
    /// does not parse is a per-clause diagnostic on the warning sink, not the
    /// end of the load — the reader resyncs to the next terminator dot and the
    /// clauses after the bad one still load. Same entries the compile
    /// toolchain collects as compile errors (ShmoCompiler); the load
    /// predicates of Edinburgh descent report and continue the same way.
    ///
    /// <para><see cref="PrologEngine.StrictConsultSyntax"/> restores the
    /// all-or-nothing outcome for callers that compile rather than load (the
    /// bundle writer validating hand-built sources): there a clause that does
    /// not parse must fail the build, never bake a module quietly missing
    /// it.</para></summary>
    private static IEnumerable<Clause> ReadRecovering(ClauseReader reader, PrologEngine E)
    {
        string source = E._currentLoadFile is { } f ? $"{f}:" : "";
        foreach (var entry in reader.ReadAllCollectingErrors())
        {
            if (entry.IsError)
            {
                // ISO 7.4.2.7: an included file's error names that file.
                string where = entry.File is { } included ? $"{included}:" : source;
                if (E.StrictConsultSyntax)
                    throw entry.ResourceDetail is { } culprit
                        ? new Shumway.Core.PrologRuntimeException("resource_error", culprit)
                        : new Shumway.Core.PrologRuntimeException(
                            "syntax_error", $"{where}{entry.ErrorMessage}");
                if (entry.IsResourceLimit)
                    E.Warn($"error: {where}clause skipped: {entry.ErrorMessage}");
                // Under Arity's syntaxerrors off the clause is skipped without
                // a word, its code kept for errcode/2.
                else if (!E.Streams.SyntaxErrorFails())
                    E.Warn($"syntax error: {where}{entry.ErrorMessage}");
            }
            else if (entry.Clause is not null)
                yield return entry.Clause;
        }
    }

    private static Term QualifyGoalForModule(Term goal, string moduleName)
        => moduleName == PrologEngine.DefaultModuleName
            ? goal
            : new CompoundTerm("call", new Term[]
            {
                new CompoundTerm(ModuleRewrite.MqualFunctor,
                    new[] { (Term)new AtomTerm(moduleName), goal }),
            });

    /// <summary>How long a directive may read in a diagnostic before its
    /// arguments are elided.</summary>
    private const int DirectiveTextLimit = 120;

    /// <summary>How a directive reads in a warning: without the wrapper the
    /// consult put around it, and bounded.
    ///
    /// <para>A directive carries a term of any size — a foreign-interface
    /// declaration listing four hundred functions renders to forty kilobytes,
    /// and one unreadable line of that is worse than a short one that names
    /// which directive it was. Big arguments become <c>...</c>, so the head
    /// survives, which is the part that identifies it.</para></summary>
    private static string DescribeDirective(Term goal)
    {
        Term shown = goal;
        string prefix = "";
        // QualifyGoalForModule's wrapper, read back as the M:G it stands for.
        if (shown is CompoundTerm { Functor: "call", Args.Length: 1 } wrapper)
            shown = wrapper.Args[0];
        if (shown is CompoundTerm { Args.Length: 2 } qual
            && qual.Functor == ModuleRewrite.MqualFunctor)
        {
            prefix = qual.Args[0] + ":";
            shown = qual.Args[1];
        }

        string text = shown.ToString() ?? "";
        if (text.Length <= DirectiveTextLimit) return prefix + text;

        if (shown is CompoundTerm big)
        {
            var args = new string[big.Args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                string arg = big.Args[i].ToString() ?? "";
                args[i] = arg.Length <= DirectiveTextLimit / 2 ? arg : "...";
            }
            string elided = $"{big.Functor}({string.Join(", ", args)})";
            if (elided.Length <= DirectiveTextLimit) return prefix + elided;
        }
        return prefix + text[..DirectiveTextLimit] + "...";
    }

    /// <summary>ISO 7.4.2.7 <c>:- include(Spec)</c>: <paramref name="reader"/>
    /// reads the text of the file next. A relative name resolves against the
    /// directory of the text that names it. A file that cannot be included is
    /// reported as a raising directive is, and the load goes on.</summary>
    private void Include(ClauseReader reader, Term spec)
    {
        string? dir = reader.IncludedFile is { } including
            ? Path.GetDirectoryName(including)
            // ADR-071: text with no file of its own includes relative to the
            // engine's directory when it has one.
            : E._consultBaseDir ?? (E._directory.IsPerEngine ? E._directory.Current : null);
        // One the program may not read is refused, there or not.
        string? file = Shumway.Compiler.Parsing.SourceInclusion.Resolve(spec, dir, LibraryText, out Term? formal,
            name => !E._directory.MayRead(name) || E.SourceFileExists(name));
        if (file is not null && !E._directory.MayRead(file))
            formal = new CompoundTerm("permission_error", new Term[]
                { new AtomTerm("open"), new AtomTerm("source_sink"), spec });
        else if (file is not null)
        {
            var open = new List<string?>(reader.IncludedFiles) { E._currentLoadFile };
            formal = Shumway.Compiler.Parsing.SourceInclusion.Cycle(spec, file, open);
        }
        if (formal is null)
        {
            try
            {
                string text = E.SourceInMemory(file!)
                    ?? Shumway.Core.TextFile.ReadAllText(file!, E._flags.DefaultTextEncoding);
                reader.Include(Shumway.Compiler.Parsing.SourceInclusion.LexerFor(file!, text, E._flags), file!);
                if (_recordedConsults > 0)
                    E._consultHistory.Add(new SavedSource(text, file, nested: true));
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                formal = new CompoundTerm("permission_error", new Term[]
                    { new AtomTerm("open"), new AtomTerm("source_sink"), spec });
            }
        }
        E.Warn($"Warning: directive raised: {DescribeDirective(new CompoundTerm("include", new[] { spec }))}: "
            + AstTermRenderer.Render(Shumway.Compiler.Parsing.SourceInclusion.Ball(formal), 999,
                E.Operators, quoted: true));

        // library(Name): the library's source on the search path.
        string? LibraryText(string name)
        {
            foreach (string libDir in E.EnumerateLibraryDirs())
                if (Shumway.Compiler.Parsing.SourceInclusion.Existing(name, libDir, E.ProgramFileExists) is { } found)
                    return found;
            return null;
        }
    }

    /// <summary>A <c>:- set_prolog_flag(F, V)</c> directive, set as the runtime
    /// builtin sets it; what the builtin raises is reported as a raising
    /// directive's goal is (<see cref="RunConsultGoal"/>).</summary>
    private void SetFlagFromDirective(CompoundTerm directive)
    {
        try
        {
            MetaBuiltins.ApplySetPrologFlag(E, directive.Args[0], directive.Args[1], E._liveConsultEngine);
        }
        catch (ShumwayPrologException ex)
        {
            Term ball = IsoError.CloseContext(ex.Term, "set_prolog_flag", 2);
            E.Warn($"Warning: directive raised: {DescribeDirective(directive)}: "
                + AstTermRenderer.Render(ball, 999, E.Operators, quoted: true));
        }
    }

    /// <summary>Runs a consult-time goal (a <c>:- Goal</c> directive, an
    /// <c>initialization/1</c> goal) once the file's clauses are in place. A goal
    /// that fails or raises warns and loading goes on; <c>halt/0-1</c> and
    /// <c>abort/0</c> end the load, propagated. An undefined predicate, the
    /// classic <c>:- use_module</c> typo, is an <c>existence_error</c> warning,
    /// not silence.
    /// <para>A file loaded by a running goal (<c>consult/1</c>, <c>use_module/1</c>)
    /// runs its goals on that goal's activation, through the prelude's
    /// <c>'$consult_goal'/1</c>, against the code the consult just linked live.
    /// Not as a query of its own: a query's setup rebuilds the compiled program
    /// whenever the program changed, so a load of many files with a directive
    /// each (every Logtalk entity) rebuilt it per file, quadratic in the files.
    /// A host consult has no running goal and runs each goal as a query.</para></summary>
    /// <summary>A file's or a bundle's <c>:- initialization/1</c> goal, run
    /// in its module at the end of the load. The host is told while it runs
    /// (<see cref="PrologEngine.InitializationRunning"/>).</summary>
    internal void RunInitializationGoal(Term goal, string moduleName)
    {
        E.InitializationRunning?.Invoke(true);
        try
        {
            RunConsultGoal(QualifyGoalForModule(goal, moduleName),
                "initialization goal", goal.ToString() ?? "");
        }
        finally { E.InitializationRunning?.Invoke(false); }
    }

    private void RunConsultGoal(Term goal, string what, string described)
    {
        if (TryRunLoadGoal(goal, out Term? ball, out string? message, out string? trace)) return;
        if (ball is null && message is null)
            E.Warn($"Warning: {what} failed: {described}");
        else
            E.Warn($"Warning: {what} raised: {described}: "
                + (ball is null ? message : AstTermRenderer.Render(ball, 999, E.Operators, quoted: true)));
        if (trace is not null) E.Warn(trace);
    }

    /// <summary>Runs the condition of an <c>:- if</c> or <c>:- elif</c> that
    /// only a goal answers: whether it succeeds. One that raises is reported
    /// and taken as false.</summary>
    private bool RunConditionGoal(Term condition)
    {
        if (TryRunLoadGoal(condition, out Term? ball, out string? message, out string? trace)) return true;
        if (ball is not null || message is not null)
            E.Warn($"Warning: :- if/elif condition raised: {DescribeDirective(condition)}: "
                + (ball is null ? message : AstTermRenderer.Render(ball, 999, E.Operators, quoted: true)));
        if (trace is not null) E.Warn(trace);
        return false;
    }

    // Runs a goal of the load once: whether it succeeded, and what it raised.
    private bool TryRunLoadGoal(Term goal, out Term? ball, out string? message, out string? trace)
    {
        // The file's clauses are in place: its goal is the program running,
        // and promotes as any other (ADR-011, clause selection amendment). The
        // load puts the suspension back as it found it when it ends.
        E.IlPromotion.PromotionsSuspended = false;
        bool ok;
        ball = null;
        message = null;
        trace = null;
        if (E._liveConsultEngine is { } live && live.ReentrantSolve is { } solve)
        {
            E.ConsultGoalOutcome = null;
            try
            {
                // The wrapper itself always succeeds. halt, abort and a host
                // failure propagate, as from any other goal of the running query.
                solve(Materializer.MaterializeAsCell(live,
                    new CompoundTerm(ConsultGoalWrapper, new[] { goal })));
                Term? outcome = E.ConsultGoalOutcome;
                ok = outcome is null;
                if (outcome is CompoundTerm { Functor: "raised", Args: [var raised] })
                    ball = raised;
            }
            finally { E.ConsultGoalOutcome = null; }
        }
        else
        {
            try
            {
                E.LastHaltExitCode = null;
                ok = false;
                foreach (var sol in E.QueryAll(goal)) { ok = sol.Success; break; }
                // halt/0-1 does not reach us as an exception: QueryAll catches it
                // and reports the goal as failed, leaving the code behind in
                // E.LastHaltExitCode. Re-raise it: halting from a consult-time
                // goal ends the load, as under SWI.
                if (E.LastHaltExitCode is int exitCode)
                    throw new PrologHaltException(exitCode);
            }
            catch (PrologHaltException) { throw; }
            catch (PrologAbortException) { throw; }
            catch (Exception ex)
            {
                ok = false;
                ball = BallOf(ex);
                message = ex.Message;
                if (Environment.GetEnvironmentVariable("SHUMWAY_DEBUG_TRACE") == "1")
                    trace = ex.StackTrace ?? "";
            }
        }
        return ok;
    }

    /// <summary>The prelude predicate a live consult runs its goals through.</summary>
    private const string ConsultGoalWrapper = "$consult_goal";

    /// <summary>The ball a consult-time goal's exception carries: the thrown
    /// term, or the ISO error term of a runtime error; null for a host failure.</summary>
    private static Term? BallOf(Exception ex) => ex switch
    {
        ShumwayPrologException spe => spe.Term,
        Shumway.Core.PrologRuntimeException pre => MetaBuiltins.TranslateRuntimeError(pre),
        _ => null,
    };

    /// <summary>Enforces the contiguity rule for clauses inside a single
    /// consulted source. Clauses for the same functor must
    /// be adjacent unless the functor is declared <c>:- discontiguous</c>.
    /// Splitting them is almost always a bug — the discontiguous
    /// declaration is the explicit opt-in that turns the diagnostic
    /// off for predicates that legitimately need scattered
    /// definitions. A multifile predicate is not checked: its clauses come
    /// from several sources, and a file that gathers them interleaves them.</summary>
    private void ValidateContiguity(
        IReadOnlyList<Clause> clauses, HashSet<int>? discontiguous, HashSet<int>? multifile)
    {
        bool warnOnly = E.Flags.DiscontiguousCheck == "warning";
        // Arity loads a predicate's clauses where the text has them, in its
        // order: under arity_compat a split is neither an error nor a warning.
        bool accepted = E.Flags.ArityCompat;
        // A module-qualified head (`prolog:message(X) --> …`) is a multifile
        // contribution to another module's predicate — inherently scattered
        // among a file's own clauses (SWI hook idiom). All of them share the
        // head functor `:` — arity 2 for plain clauses, arity 4 for a
        // qualified DCG head (HeadFunctorIdOf reports the outer functor at
        // the DCG-expanded arity) — so keying contiguity on `:` produces
        // spurious errors; exempt it.
        int colonAtomId = AtomTable.Intern(":", permanent: true).Id;
        int colonFid2 = FunctorTable.Intern(colonAtomId, 2);
        int colonFid4 = FunctorTable.Intern(colonAtomId, 4);
        var state = _contiguity ?? new ContiguityState();
        var closed = state.Closed;
        int? currentFid = state.Current;
        foreach (var clause in clauses)
        {
            int fid = HeadFunctorIdOf(clause);
            if (fid == colonFid2 || fid == colonFid4) continue;
            if (currentFid is null)
            {
                currentFid = fid;
                continue;
            }
            if (fid == currentFid) continue;
            // Functor changed: mark the previous one as closed.
            closed.Add(currentFid.Value);
            currentFid = fid;
            if (closed.Contains(fid)
                && (discontiguous is null || !discontiguous.Contains(fid))
                && multifile?.Contains(fid) != true
                && !E.IsMultifileFunctor(fid)
                // term_expansion / goal_expansion are hooks — implicitly
                // discontiguous + multifile in every Prolog; a library scatters
                // their clauses among helpers (format.pl, clpz.pl).
                && !PrologEngine.IsGlobalHookFunctor(fid))
            {
                if (accepted) continue;
                var (atomId, arity) = FunctorTable.Lookup(fid);
                string functorName = AtomTable.GetById(atomId)?.Name ?? "?";
                string message =
                    $"Clauses for {functorName}/{arity} are not contiguous. "
                    + $"Either reorder them so they appear together, or add "
                    + $":- discontiguous {functorName}/{arity}. at the top of "
                    + "the source.";
                if (warnOnly)
                {
                    // discontiguous_check=warning: the SWI/Trealla field
                    // behavior — report, accept, keep checking.
                    E.Warn("Warning: " + message);
                    continue;
                }
                throw new InvalidOperationException(message);
            }
        }
        state.Current = currentFid;
    }

    /// <summary>The module-local (non-public) head functors of this consult's
    /// clause set — the set a <see cref="ModuleRewrite.Context"/> mangles.</summary>
    private static HashSet<int> ComputeConsultLocalFunctors(
        IEnumerable<Clause> clauses, HashSet<int> publicFunctors)
    {
        var locals = new HashSet<int>();
        foreach (var c in clauses)
        {
            if (!PrologEngine.TryExtractHead(c, out string name, out int arity)) continue;
            int fid = FunctorTable.Intern(
                AtomTable.Intern(name, permanent: true).Id, arity);
            if (!publicFunctors.Contains(fid) && !PrologEngine.IsGlobalHookFunctor(fid))
                locals.Add(fid);
        }
        return locals;
    }

    /// <summary>Whether this clause defines a predicate the scryer dialect
    /// load replaces with Shumway's own (see
    /// <see cref="ScryerShim.ReplacedDefinitions"/>).</summary>
    private static bool IsReplacedDialectDefinition(string moduleName, Clause clause)
    {
        if (clause.Kind == ClauseKind.Directive) return false;
        var (atomId, arity) = FunctorTable.Lookup(HeadFunctorIdOf(clause));
        string name = AtomTable.GetById(atomId)?.Name ?? "";
        return ScryerShim.ReplacedDefinitions.Contains((moduleName, name, arity));
    }

    internal static int HeadFunctorIdOf(Clause clause)
    {
        if (clause.Kind != ClauseKind.DcgRule && clause.HeadFidMemo != 0)
            return clause.HeadFidMemo - 1;
        // Rule and DcgRule both encode (head, body) under args[0] /
        // args[1] of their wrapping compound. For DcgRule the
        // contiguity comparison must use the *expanded* arity
        // (Arity + 2 for the diff-list pair) to match what
        // DcgTransform.Apply will produce later in the pipeline —
        // otherwise a file mixing DCG rules and regular clauses of
        // the same name/arity ends up flagged.
        Term head;
        int arityOffset = 0;
        if ((clause.Kind == ClauseKind.Rule || clause.Kind == ClauseKind.DcgRule
                || clause.Kind == ClauseKind.SsuRule)
            && clause.Term is CompoundTerm wrap && wrap.Args.Length == 2)
        {
            head = wrap.Args[0];
            if (clause.Kind == ClauseKind.DcgRule)
            {
                arityOffset = 2;
                // A pushback (semicontext) DCG head `RealHead, PushBack --> Body`
                // groups under RealHead, not `,/4` (else a DCG with pushback
                // clauses is wrongly flagged non-contiguous — Scryer's simplex).
                if (head is CompoundTerm { Functor: ",", Args: [var dcgHead, _] })
                    head = dcgHead;
            }
            // An SSU rule's head is the left of `=>`, minus any leading guard:
            // `(Head, Guard) => Body` groups under Head, so its clauses stay
            // contiguous with each other (and never as one `=>/2` predicate).
            if (clause.Kind == ClauseKind.SsuRule
                && head is CompoundTerm { Functor: ",", Args: [var ssuHead, _] })
                head = ssuHead;
        }
        else
        {
            head = clause.Term;
        }
        int fid = head switch
        {
            AtomTerm a => FunctorTable.Intern(
                AtomTable.Intern(a.Name, permanent: true).Id, arityOffset),
            CompoundTerm c => FunctorTable.Intern(
                AtomTable.Intern(c.Functor, permanent: true).Id, c.Args.Length + arityOffset),
            _ => throw new InvalidOperationException(
                $"Clause head must be an atom or compound, got {head.GetType().Name}."),
        };
        if (clause.Kind != ClauseKind.DcgRule) clause.HeadFidMemo = fid + 1;
        return fid;
    }

    /// <summary>Matches the shape used by <c>:- discontiguous</c> and
    /// <c>:- multifile</c> — a Name/Arity term or a list of them. Returns
    /// <c>false</c> when the directive functor doesn't match, throws on a
    /// malformed argument.</summary>
    private static bool TryReadFunctorIndicatorDirective(
        Term body, string directiveName, out List<(string Name, int Arity)> specs)
    {
        specs = new List<(string, int)>();
        if (body is not CompoundTerm c || c.Functor != directiveName || c.Args.Length != 1)
            return false;
        Term arg = c.Args[0];
        if (TryReadFunctorSpec(arg, out var single))
        {
            specs.Add(single);
            return true;
        }
        if (TryReadFunctorSpecList(arg, specs))
            return true;
        if (TryReadFunctorSpecConjunction(arg, specs))
            return true;
        throw new InvalidOperationException(
            $"Malformed :- {directiveName} directive (expected Name/Arity, a list of them, "
            + "or a comma-separated sequence).");
    }

    /// <summary>ADR-077: gives each <c>:- table</c>d predicate its tabled
    /// form. Its clauses stay as written, all together, under
    /// <c>'$shum_tbase$p'/N</c>, and <c>p/N</c> becomes one clause that hands
    /// the call to the evaluation:
    /// <c>p(V..) :- '$tbl_call'(Module, p(V..), '$shum_tbase$p'(V..))</c>.
    /// Nothing is made public: the goal of the clauses is a meta-argument of
    /// <c>'$tbl_call'/3</c>, which the module's own rewriting qualifies.
    ///
    /// <para>In every clause of the text, a negation whose goal names a
    /// tabled predicate becomes <c>tnot/1</c>, the negation the evaluation
    /// knows it is under.</para></summary>
    /// <param name="known">The tabled predicates a negation is marked for:
    /// those of the text and those loaded before it. Null: those of the text.</param>
    /// <param name="driven">The tabled predicates an earlier segment of the
    /// source gave clauses, and so the clause that calls the evaluation.</param>
    /// <param name="given">The tabled predicates, by module, that have the
    /// clause that calls the evaluation; those given one here are added.</param>
    /// <param name="always">The tabled predicates that get the calling clause
    /// though the text has no clause for them: those it declares, whose
    /// clauses another text may give, and those whose clauses are in the
    /// dynamic store.</param>
    internal static List<Clause> TransformTabledPredicates(
        List<Clause> clauses, HashSet<int> tabled, string module,
        HashSet<int>? driven = null, HashSet<int>? known = null,
        HashSet<(string Module, int Functor)>? given = null, HashSet<int>? always = null)
    {
        var names = new HashSet<(string Name, int Arity)>();
        foreach (int fid in known ?? tabled)
        {
            var (atomId, arity) = FunctorTable.Lookup(fid);
            names.Add((AtomTable.GetById(atomId)!.Name, arity));
        }
        var result = new List<Clause>(clauses.Count + tabled.Count);
        var present = new List<int>();
        var seen = new HashSet<int>();
        foreach (var c in clauses)
        {
            Term term = MarkTabledNegations(c, names);
            if (TabledHeadOf(c.Kind, term, out Term? head, out int extra)
                && head is AtomTerm or CompoundTerm)
            {
                string n = head is CompoundTerm hc ? hc.Functor : ((AtomTerm)head).Name;
                int a = (head is CompoundTerm ha ? ha.Args.Length : 0) + extra;
                int fid = FunctorTable.Intern(AtomTable.Intern(n, permanent: true).Id, a);
                if (tabled.Contains(fid))
                {
                    if (seen.Add(fid)) present.Add(fid);
                    term = ReplaceHead(term, head, Rehead(head, GeneratedNames.TableBase + n));
                }
            }
            result.Add(ReferenceEquals(term, c.Term) ? c : new Clause(c.Kind, term, c.Position));
        }
        if (always is not null)
            foreach (int fid in always)
                if (seen.Add(fid)) present.Add(fid);
        foreach (int fid in present)
        {
            // One clause that calls the evaluation, whatever the texts that
            // give the predicate clauses.
            if (driven?.Contains(fid) == true) continue;
            if (given is not null && !given.Add((module, fid))) continue;
            var (atomId, arity) = FunctorTable.Lookup(fid);
            result.Add(MakeTableDriverClause(AtomTable.GetById(atomId)!.Name, arity, module));
        }
        return result;
    }

    // The head of the predicate a clause defines, where it sits in a rule,
    // a grammar rule (which defines two arguments more) and a single-sided
    // rule, each with or without a second part beside the head.
    private static bool TabledHeadOf(ClauseKind kind, Term term, out Term? head, out int extra)
    {
        extra = 0;
        head = null;
        switch (kind)
        {
            case ClauseKind.Directive:
                return false;
            case ClauseKind.DcgRule when term is CompoundTerm { Args.Length: 2 } dcg:
                head = dcg.Args[0] is CompoundTerm { Functor: ",", Args.Length: 2 } pushback
                    ? pushback.Args[0] : dcg.Args[0];
                extra = 2;
                return true;
            case ClauseKind.Rule when term is CompoundTerm { Args.Length: 2 } rule:
                head = rule.Args[0];
                return true;
            default:
                if (term is CompoundTerm { Functor: "=>", Args.Length: 2 } ssu)
                {
                    head = ssu.Args[0] is CompoundTerm { Functor: ",", Args.Length: 2 } guarded
                        ? guarded.Args[0] : ssu.Args[0];
                    return true;
                }
                head = term;
                return kind == ClauseKind.Fact;
        }
    }

    // The clause's term with one head in the place of the other.
    private static Term ReplaceHead(Term term, Term head, Term renamed)
    {
        if (ReferenceEquals(term, head)) return renamed;
        var clause = (CompoundTerm)term;
        Term left = ReferenceEquals(clause.Args[0], head)
            ? renamed
            : new CompoundTerm(",", new[] { renamed, ((CompoundTerm)clause.Args[0]).Args[1] })
                { Position = clause.Args[0].Position };
        return new CompoundTerm(clause.Functor, new[] { left, clause.Args[1] }) { Position = clause.Position };
    }

    // The clause's term with the negations over a tabled goal marked, in its
    // body; a grammar rule's, in its {}/1 goals.
    private static Term MarkTabledNegations(Clause c, HashSet<(string Name, int Arity)> tabled)
    {
        if (c.Kind == ClauseKind.Directive || c.Term is not CompoundTerm { Args.Length: 2 } rule) return c.Term;
        bool grammar = c.Kind == ClauseKind.DcgRule;
        if (!grammar && c.Kind != ClauseKind.Rule && rule.Functor != "=>") return c.Term;
        Term body = MarkGoal(rule.Args[1], tabled, grammar);
        return ReferenceEquals(body, rule.Args[1])
            ? c.Term
            : new CompoundTerm(rule.Functor, new[] { rule.Args[0], body }) { Position = rule.Position };
    }

    // A goal with every negation over a tabled goal written tnot/1. Only
    // goal positions are read: a term that is data stays as written. In a
    // grammar body only a {}/1 holds goals.
    private static Term MarkGoal(Term goal, HashSet<(string Name, int Arity)> tabled, bool grammar)
    {
        // The right spine of a conjunction is the body's length: no frame per goal.
        if (goal is CompoundTerm { Functor: ",", Args.Length: 2 })
        {
            var spine = new List<CompoundTerm>();
            Term cur = goal;
            while (cur is CompoundTerm { Functor: ",", Args.Length: 2 } conj)
            {
                spine.Add(conj);
                cur = conj.Args[1];
            }
            Term tail = MarkGoal(cur, tabled, grammar);
            bool changed = !ReferenceEquals(tail, cur);
            for (int i = spine.Count - 1; i >= 0; i--)
            {
                Term left = MarkGoal(spine[i].Args[0], tabled, grammar);
                changed |= !ReferenceEquals(left, spine[i].Args[0]);
                tail = changed
                    ? new CompoundTerm(",", new[] { left, tail }) { Position = spine[i].Position }
                    : spine[i];
            }
            return tail;
        }
        if (goal is not CompoundTerm c) return goal;
        Term Sub(int at) => MarkGoal(c.Args[at], tabled, grammar);
        Term With(params (int At, Term Arg)[] parts)
        {
            Term[]? args = null;
            foreach (var (at, arg) in parts)
            {
                if (ReferenceEquals(arg, c.Args[at])) continue;
                args ??= (Term[])c.Args.Clone();
                args[at] = arg;
            }
            return args is null ? c : new CompoundTerm(c.Functor, args) { Position = c.Position };
        }
        switch (c.Functor, c.Args.Length)
        {
            case (";", 2) or ("->", 2) or ("*->", 2):
                return With((0, Sub(0)), (1, Sub(1)));
            case ("{}", 1) when grammar:
                return With((0, MarkGoal(c.Args[0], tabled, grammar: false)));
            case (":", 2) when !grammar:
                return With((1, Sub(1)));
            case ("\\+", 1) or ("not", 1):
                if (grammar) return With((0, Sub(0)));
                return NamesTabled(c.Args[0], tabled)
                    ? new CompoundTerm("tnot", new[] { Sub(0) }) { Position = c.Position }
                    : With((0, Sub(0)));
            case ("forall", 2) when !grammar:
                if (!NamesTabled(c, tabled)) return With((0, Sub(0)), (1, Sub(1)));
                // forall(C, A) is \+ (C, \+ A).
                return new CompoundTerm("tnot", new Term[]
                {
                    new CompoundTerm(",", new[]
                    {
                        Sub(0), new CompoundTerm("tnot", new[] { Sub(1) }) { Position = c.Position },
                    }) { Position = c.Position },
                }) { Position = c.Position };
            case ("call", 1) or ("once", 1) or ("ignore", 1) when !grammar:
                return With((0, Sub(0)));
            case ("findall", 3) or ("findall", 4) or ("aggregate_all", 3) when !grammar:
                return With((1, Sub(1)));
            case ("bagof", 3) or ("setof", 3) when !grammar:
            {
                // Under its ^ prefixes.
                var prefixes = new List<CompoundTerm>();
                Term inner = c.Args[1];
                while (inner is CompoundTerm { Functor: "^", Args.Length: 2 } caret)
                {
                    prefixes.Add(caret);
                    inner = caret.Args[1];
                }
                Term marked = MarkGoal(inner, tabled, grammar);
                if (ReferenceEquals(marked, inner)) return c;
                for (int i = prefixes.Count - 1; i >= 0; i--)
                    marked = new CompoundTerm("^", new[] { prefixes[i].Args[0], marked }) { Position = prefixes[i].Position };
                return With((1, marked));
            }
            case ("catch", 3) when !grammar:
                return With((0, Sub(0)), (2, Sub(2)));
            default:
                return c;
        }
    }

    // Whether a term names a tabled predicate anywhere in it.
    private static bool NamesTabled(Term root, HashSet<(string Name, int Arity)> tabled)
    {
        var work = new List<Term>(16) { root };
        while (work.Count > 0)
        {
            Term t = work[^1];
            work.RemoveAt(work.Count - 1);
            switch (t)
            {
                case AtomTerm a when tabled.Contains((a.Name, 0)):
                    return true;
                case CompoundTerm c:
                    if (tabled.Contains((c.Functor, c.Args.Length))) return true;
                    for (int i = 0; i < c.Args.Length; i++) work.Add(c.Args[i]);
                    break;
            }
        }
        return false;
    }

    // The predicates a text loaded before this one declared tabled in the
    // module: a text that adds clauses to one adds them to its kept name.
    private HashSet<int> TabledIn(string module)
    {
        var own = new HashSet<int>();
        foreach (var (declaredIn, fid) in E.Tables.DeclaredIn)
            if (declaredIn == module) own.Add(fid);
        return own;
    }

    // The clause, under the kept name when it defines a tabled predicate of
    // the module: a clause another source writes for it (ADR-055).
    private Clause KeptIfTabledIn(string module, Clause c)
    {
        if (E.Tables.DeclaredIn.Count == 0
            || !TabledHeadOf(c.Kind, c.Term, out Term? head, out int extra)
            || head is not (AtomTerm or CompoundTerm))
            return c;
        string n = head is CompoundTerm hc ? hc.Functor : ((AtomTerm)head).Name;
        int a = (head is CompoundTerm ha ? ha.Args.Length : 0) + extra;
        if (!E.Tables.DeclaredIn.Contains((module, FunctorTable.Intern(AtomTable.Intern(n, permanent: true).Id, a))))
            return c;
        return new Clause(c.Kind, ReplaceHead(c.Term, head, Rehead(head, GeneratedNames.TableBase + n)), c.Position);
    }

    /// <summary>A clause's term with the name of its head changed: a fact,
    /// a rule, or a single-sided rule with or without a guard.</summary>
    internal static Term WithHead(Term term, string name)
    {
        if (term is CompoundTerm { Functor: ":-" or "=>", Args.Length: 2 } rule)
        {
            Term head = rule.Functor == "=>" && rule.Args[0] is CompoundTerm { Functor: ",", Args.Length: 2 } guarded
                ? guarded.Args[0] : rule.Args[0];
            return ReplaceHead(term, head, Rehead(head, name));
        }
        return Rehead(term, name);
    }

    private static Clause MakeRule(Term head, Term body)
        => Clause.From(new CompoundTerm(":-", new[] { head, body }));

    private static Term Rehead(Term head, string newName) => head switch
    {
        CompoundTerm ct => new CompoundTerm(newName, ct.Args),
        _ => new AtomTerm(newName),
    };

    private static Clause MakeTableDriverClause(string name, int arity, string module)
    {
        Term head, kept;
        if (arity == 0)
        {
            head = new AtomTerm(name);
            kept = new AtomTerm(GeneratedNames.TableBase + name);
        }
        else
        {
            var vars = new Term[arity];
            for (int i = 0; i < arity; i++) vars[i] = new VarTerm("_Tbl" + i);
            head = new CompoundTerm(name, vars);
            kept = new CompoundTerm(GeneratedNames.TableBase + name, vars);
        }
        return MakeRule(head, new CompoundTerm("$tbl_call", new[] { new AtomTerm(module), head, kept }));
    }

    private static bool TryReadModuleDirective(Term body, out string name) =>
        TryReadModuleDirective(body, out name, out _);

    /// <summary>ADR-046 — the <c>op(P, T, Name)</c> entries of a module's
    /// export list (each Name may be an atom or a list of atoms).</summary>
    private static List<(int Precedence, OperatorType Type, string Name)>
        CollectExportedOps(Term exportList)
    {
        var ops = new List<(int, OperatorType, string)>();
        Term cursor = exportList;
        while (cursor is CompoundTerm { Functor: ".", Args: [var element, var rest] })
        {
            if (element is CompoundTerm { Functor: "op",
                    Args: [IntTerm prec, AtomTerm type, var names] }
                && TryParseOperatorType(type.Name, out OperatorType t))
            {
                if (names is AtomTerm one)
                    ops.Add(((int)prec.Value, t, one.Name));
                else
                {
                    Term nc = names;
                    while (nc is CompoundTerm { Functor: ".", Args: [AtomTerm n, var nrest] })
                    {
                        ops.Add(((int)prec.Value, t, n.Name));
                        nc = nrest;
                    }
                }
            }
            cursor = rest;
        }
        return ops;
    }

    private static bool TryParseOperatorType(string s, out OperatorType t)
    {
        switch (s)
        {
            case "fx": t = OperatorType.Fx; return true;
            case "fy": t = OperatorType.Fy; return true;
            case "xfx": t = OperatorType.Xfx; return true;
            case "xfy": t = OperatorType.Xfy; return true;
            case "yfx": t = OperatorType.Yfx; return true;
            case "xf": t = OperatorType.Xf; return true;
            case "yf": t = OperatorType.Yf; return true;
            default: t = default; return false;
        }
    }

    /// <summary>Recognises <c>:- module(Name)</c> (Shumway's one-arg form) and
    /// the standard ISO/SWI/Scryer two-arg <c>:- module(Name, ExportList)</c>.
    /// For the two-arg form the export list (a list of <c>Name/Arity</c>
    /// predicate indicators — any non-PI entries such as <c>op/3</c> exports are
    /// skipped) is returned so the caller can register the exports as public,
    /// exactly as if each appeared in a <c>:- public</c> directive.</summary>
    private static bool TryReadModuleDirective(
        Term body, out string name, out List<(string Name, int Arity)>? exports)
    {
        exports = null;
        if (body is CompoundTerm m && m.Functor == "module")
        {
            if (m.Args.Length == 1 && m.Args[0] is AtomTerm a1)
            {
                name = a1.Name;
                return true;
            }
            if (m.Args.Length == 2 && m.Args[0] is AtomTerm a2)
            {
                name = a2.Name;
                // Parse the export list leniently: collect every Name/Arity
                // indicator, skipping entries we don't understand (op/3, etc.).
                var ex = new List<(string, int)>();
                Term cursor = m.Args[1];
                while (cursor is CompoundTerm cons && cons.Functor == "."
                    && cons.Args.Length == 2)
                {
                    if (TryReadFunctorSpec(cons.Args[0], out var spec))
                        ex.Add(spec);
                    cursor = cons.Args[1];
                }
                // ADR-038 — a non-null (even empty) export list is the signal that
                // this is the two-arg module form → export-qualified.
                exports = ex;
                return true;
            }
        }
        name = "";
        return false;
    }

    /// <summary>stc#70 -- terms are unbounded, procedures are not: a clause
    /// whose head is wider than <see cref="Shumway.Core.RuntimeCaps.MaxProcedureArity"/>
    /// cannot be defined (a DCG head gains its two hidden arguments in the
    /// translation, so they count). Raised per clause, so the consult reports
    /// it the way it reports any bad clause and carries on.</summary>
    private static void CheckProcedureArity(Clause clause)
    {
        Term head = clause.Term;
        if (clause.Kind is ClauseKind.Rule or ClauseKind.DcgRule or ClauseKind.SsuRule
            && head is CompoundTerm { Args.Length: 2 } wrap)
            head = wrap.Args[0];
        int arity = head is CompoundTerm hc ? hc.Args.Length : 0;
        if (clause.Kind == ClauseKind.DcgRule) arity += 2;
        if (arity > Shumway.Core.RuntimeCaps.MaxProcedureArity)
            throw new ShumwayPrologException(
                IsoError.RepresentationError("max_procedure_arity"));
    }

    private static bool TryReadDynamicDirective(
        Term body, out List<(string Name, int Arity)> specs)
    {
        specs = new List<(string, int)>();
        // `visible` is Arity's spelling for a mutable, exported predicate. We
        // map it to `dynamic`: an Arity `:- visible foo/N.` predicate with
        // clauses stays ISO-mutable (assert/retract allowed), but — when it has
        // clauses — also gets a build-time WAM/IL snapshot that runs from the
        // first call and is evicted the instant it is mutated (ADR-023 priming).
        // `thread_local` is SWI's per-thread dynamic — Shumway activations are
        // single-threaded, so thread-local is engine-local: plain dynamic.
        if (body is not CompoundTerm c
            || (c.Functor != "dynamic" && c.Functor != "visible"
                && c.Functor != "thread_local")
            || c.Args.Length != 1)
            return false;
        Term arg = c.Args[0];
        // SWI decoration over the whole group: `:- dynamic (a/1, b/2) as
        // volatile.` — strip it here; per-indicator `as` strips in
        // TryReadFunctorSpec.
        while (arg is CompoundTerm { Functor: "as", Args: [var g, _] }) arg = g;
        if (TryReadFunctorSpec(arg, out var single))
        {
            specs.Add(single);
            return true;
        }
        if (TryReadFunctorSpecList(arg, specs))
            return true;
        // GNU-style grouped form: :- dynamic a/0, b/1, c/2.
        if (TryReadFunctorSpecConjunction(arg, specs))
            return true;
        throw new InvalidOperationException(
            "Malformed :- dynamic directive (expected Name/Arity, a list of them, "
            + "or a comma-separated sequence).");
    }

    private static bool TryReadPublicDirective(
        Term body, out List<(string Name, int Arity)> publics)
    {
        publics = new List<(string, int)>();
        if (body is not CompoundTerm c || c.Functor != "public" || c.Args.Length != 1)
            return false;

        // A single Name/Arity term, a list of them, or a comma-
        // separated sequence (the GNU grouped form).
        Term arg = c.Args[0];
        if (TryReadFunctorSpec(arg, out var single))
        {
            publics.Add(single);
            return true;
        }
        if (TryReadFunctorSpecList(arg, publics))
            return true;
        if (TryReadFunctorSpecConjunction(arg, publics))
            return true;
        throw new InvalidOperationException(
            "Malformed :- public directive (expected Name/Arity, a list of them, "
            + "or a comma-separated sequence).");
    }

    private static bool TryReadFunctorSpec(Term term, out (string Name, int Arity) spec)
    {
        // SWI decoration: `foo/2 as volatile` / `p/1 as incremental` — the
        // property after `as` has no Shumway meaning; read the indicator.
        while (term is CompoundTerm { Functor: "as", Args: [var decorated, _] })
            term = decorated;
        // A module-qualified indicator `Module:Name/Arity`
        // (`:- multifile user:term_expansion/6.`). With `:` looser than `/`
        // — 600 vs 400, as in GNU/SWI/Scryer — it parses as
        // :(Module, /(Name, Arity)); strip the module, since
        // discontiguous/multifile group by the bare predicate. The Arity
        // annotation form `PI:Ann` has the same shape, so tell them apart by
        // what the right side looks like: an indicator means a qualifier.
        if (term is CompoundTerm { Functor: ":", Args: [_, var qualified] }
            && qualified is CompoundTerm { Functor: "/", Args.Length: 2 })
            term = qualified;
        else if (term is CompoundTerm { Functor: ":", Args: [var annotated, _] }
            && annotated is CompoundTerm { Functor: "/", Args.Length: 2 })
            term = annotated;
        if (term is CompoundTerm slash && slash.Functor == "/" && slash.Args.Length == 2)
        {
            // The tighter grouping is accepted too — a source read under a
            // table that puts `:` below `/` yields /(:(Module, Name), Arity).
            Term nameSlot = slash.Args[0];
            if (nameSlot is CompoundTerm { Functor: ":", Args: [_, var inner] })
                nameSlot = inner;
            if (nameSlot is not AtomTerm name) { spec = ("", 0); return false; }
            Term arityTerm = slash.Args[1];
            // arity_compat — Arity annotates directive indicators:
            // `:- public foo/8:far.` / `:- public f/2:system(...)`. With `:`
            // at xfy 200 (tighter than `/` 400) that parses as
            // /(name, :(arity, Annotation)) — accept and ignore the
            // annotation. The shape has no ISO meaning, so it is stripped
            // unconditionally rather than gated (a non-Arity program can't
            // reach it with valid syntax).
            if (arityTerm is CompoundTerm colon && colon.Functor == ":"
                && colon.Args.Length == 2)
                arityTerm = colon.Args[0];
            if (arityTerm is IntTerm arity)
            {
                spec = (name.Name, (int)arity.Value);
                return true;
            }
        }
        // DCG nonterminal indicator `Name//A` (Scryer/SWI: module exports like
        // dcgs' seq//1, and dynamic/discontiguous declarations): the predicate
        // it denotes is the grammar-expanded Name/(A+2).
        if (term is CompoundTerm dslash && dslash.Functor == "//" && dslash.Args.Length == 2)
        {
            Term nameSlot = dslash.Args[0];
            if (nameSlot is CompoundTerm { Functor: ":", Args: [_, var inner2] })
                nameSlot = inner2;
            if (nameSlot is AtomTerm dcgName && dslash.Args[1] is IntTerm dcgArity)
            {
                spec = (dcgName.Name, (int)dcgArity.Value + 2);
                return true;
            }
        }
        spec = ("", 0);
        return false;
    }

    /// <summary>The import list of <c>use_module/2</c> and <c>autoload/2</c>,
    /// directive or goal: each element a predicate indicator (<c>Name/Arity</c>
    /// or <c>Name//Arity</c>) or an <c>op(P, T, Name)</c>, which adds nothing
    /// because a module's exported operators come with any import (ADR-046).
    /// A partial list or an unbound indicator is an instantiation error and any
    /// other term a type error: a malformed list is refused, not read as
    /// importing nothing.</summary>
    internal static List<(string Name, int Arity)> ReadImportList(Term list)
    {
        var imports = new List<(string, int)>();
        Term cursor = list;
        while (true)
        {
            switch (cursor)
            {
                case VarTerm:
                    throw new ShumwayPrologException(IsoError.InstantiationError());
                case AtomTerm { Name: "[]" }:
                    return imports;
                case CompoundTerm { Functor: ".", Args: [var element, var rest] }:
                    if (element is VarTerm
                        or CompoundTerm { Functor: "/" or "//", Args: [VarTerm, _] or [_, VarTerm] })
                        throw new ShumwayPrologException(IsoError.InstantiationError());
                    if (element is not CompoundTerm { Functor: "op", Args.Length: 3 })
                    {
                        if (element is CompoundTerm { Functor: "/" or "//", Args: [_, IntTerm { Value: < 0 }] }
                            || !TryReadFunctorSpec(element, out var spec))
                            throw new ShumwayPrologException(
                                IsoError.TypeError("predicate_indicator", element));
                        imports.Add(spec);
                    }
                    cursor = rest;
                    break;
                default:
                    throw new ShumwayPrologException(IsoError.TypeError("list", list));
            }
        }
    }

    /// <summary><see cref="ReadImportList"/> for a directive: its error is a
    /// load error naming the directive.</summary>
    internal static List<(string Name, int Arity)> DirectiveImportList(string directive, Term list)
    {
        try { return ReadImportList(list); }
        catch (ShumwayPrologException ex)
        {
            Term formal = ex.Term is CompoundTerm { Functor: "error", Args: [var f, _] } ? f : ex.Term;
            throw new InvalidOperationException(
                $"malformed import list in :- {directive}: {formal}");
        }
    }

    private static bool TryReadFunctorSpecList(Term list, List<(string, int)> output)
    {
        Term cursor = list;
        while (cursor is CompoundTerm cons && cons.Functor == "." && cons.Args.Length == 2)
        {
            if (!TryReadFunctorSpec(cons.Args[0], out var spec)) return false;
            output.Add(spec);
            cursor = cons.Args[1];
        }
        return cursor is AtomTerm { Name: "[]" };
    }

    /// <summary>Walks a comma-conjunction tree of <c>Name/Arity</c>
    /// specs. GNU Prolog accepts <c>:- dynamic a/0, b/1, c/2.</c> as
    /// a grouped declaration; this is the corresponding parse —
    /// the body is a right-leaning <c>,/2</c> tree whose leaves are
    /// each <c>Name/Arity</c>. Returns <c>false</c> if any leaf
    /// isn't a well-formed indicator.</summary>
    private static bool TryReadFunctorSpecConjunction(Term term, List<(string, int)> output)
    {
        if (TryReadFunctorSpec(term, out var single))
        {
            output.Add(single);
            return true;
        }
        if (term is CompoundTerm conj && conj.Functor == "," && conj.Args.Length == 2)
        {
            int savedCount = output.Count;
            if (TryReadFunctorSpecConjunction(conj.Args[0], output)
                && TryReadFunctorSpecConjunction(conj.Args[1], output))
                return true;
            output.RemoveRange(savedCount, output.Count - savedCount);
            return false;
        }
        return false;
    }

}
