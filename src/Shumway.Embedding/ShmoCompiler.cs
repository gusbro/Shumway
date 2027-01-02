using Shumway.Compiler.Ast;
using Shumway.Compiler.Lexer;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;

namespace Shumway.Embedding;

/// <summary>
/// Compiles one Prolog source file (or in-memory source) into an in-
/// memory <see cref="ShmoObject"/>. Used by the <c>shumway-compile</c>
/// CLI and by the linker's tests; the in-process embedder
/// can also call it to produce <c>.shmo</c> artifacts on the fly.
///
/// <para>Pipeline:</para>
/// <list type="number">
/// <item>Parse with <see cref="ClauseReader"/>.</item>
/// <item>Apply <see cref="DcgTransform"/> (DCG rules become normal rules
/// with the diff-list pair appended to head &amp; goals).</item>
/// <item>Walk directives for <c>:- module/1</c>, <c>:- public/1</c>,
/// <c>:- dynamic/1</c>, <c>:- ensure_linked/1</c>.</item>
/// <item>For every non-directive clause, classify the head's
/// <c>Name/Arity</c>, attach the right visibility, and walk the body
/// emitting call edges into the per-predicate call graph.</item>
/// <item>Compile the surviving rule/fact clauses via
/// <see cref="ModuleCompiler"/> and encode through
/// <see cref="CompiledModuleCodec"/>.</item>
/// </list>
///
/// <para>The linker filters out builtins from the call
/// graph and resolves the remainder against the union of every loaded
/// <c>.shmo</c>'s <c>:- public</c>/<c>:- dynamic</c> set. Anything still
/// unresolved is the missing-predicate report.</para>
/// </summary>
public static class ShmoCompiler
{
    /// <summary>every directive name some stage of the
    /// toolchain actually handles: the ShmoCompiler itself (module /
    /// public / dynamic / visible / ensure_linked), the ClauseReader's
    /// in-place pre-pass (op / set_prolog_flag / char_conversion, plus
    /// the arity_compat <c>c</c> / <c>prolog</c> section markers), and
    /// the PrologEngine consult pass (discontiguous / multifile /
    /// table / mode). Anything else is an unknown directive: under
    /// <c>arity_compat</c> it's reported as a warning and skipped
    /// (Arity sources carry directives like <c>extrn</c> that have no
    /// Shumway meaning); without the flag behaviour is unchanged.</summary>
    internal static readonly HashSet<string> RecognizedDirectives = new()
    {
        "module", "public", "dynamic", "visible", "ensure_linked",
        "op", "set_prolog_flag", "char_conversion",
        "discontiguous", "multifile", "table", "mode", "native",
        "c", "prolog", "meta_predicate", "non_counted_backtracking", "use_module",
        // ISO include/1 (expanded before this pass) + initialization/1
        // (carried to the load).
        "include", "initialization",
        // ADR-022 — the synthetic directive the ClauseReader
        // emits to carry a captured `:- c` region's raw declaration text. An
        // ignored directive until the C-subset parser consumes it (step 2).
        "$native_decls",
    };

    /// <summary>unknown directives whose arity_compat
    /// warning is suppressed entirely. Callers (or embedders) add names
    /// of directives they know are harmless noise in their corpus.
    /// Seeds <c>extrn</c> — Arity's external-predicate
    /// declaration is ubiquitous in real sources and has no Shumway
    /// meaning (the linker resolves cross-module calls itself), so it
    /// is ignored without even a warning. The engine consult path
    /// (<see cref="PrologEngine"/>'s ConsultString warning pass)
    /// consults this same set.</summary>
    public static readonly HashSet<string> SilentlyIgnoredDirectives = new()
    {
        "extrn",
        // encoding/1 is acted on before the text reaches the parser
        // (TextFile.DecodeSource re-decodes the file); by the time the
        // directive is seen here its work is done.
        "encoding",
        // SWI/SICStus declaration directives with no Shumway meaning — no-op'd so
        // a library that declares them loads (ADR-040 SWI triage). Semantics we do
        // not (yet) act on: predicate_options (option documentation),
        // module_transparent (module transparency — our $mqual threads modules),
        // create_prolog_flag (user flags), current_arithmetic_function (custom
        // eval), reexport (re-export — the importer sees the source module's
        // exports), redefine_system_predicate, det (determinism doc), at_halt
        // (halt hooks), '$hide', format_predicate (custom ~ directives), encoding
        // (we are UTF-8).
        "predicate_options", "module_transparent", "create_prolog_flag",
        "current_arithmetic_function", "reexport", "redefine_system_predicate",
        "det", "at_halt", "$hide", "format_predicate", "encoding", "volatile",
    };

    /// <summary>The indicator of a directive the consult runs and this pass
    /// drops: a goal (what the consult pipeline runs as one, by the same
    /// test); null for a declaration. <c>initialization/1</c> is carried to
    /// the load, as a compiled program runs it when it starts.</summary>
    private static string? GoalNotRun(Term directive)
    {
        (string name, int arity) = directive switch
        {
            AtomTerm a => (a.Name, 0),
            CompoundTerm c => (c.Functor, c.Args.Length),
            _ => ("", 0),
        };
        if (name.Length == 0) return null;
        // Atoms the consult reads as declarations before its goal test.
        if (arity == 0 && name is "disable_debug" or "enable_debug") return null;
        if (RecognizedDirectives.Contains(name) || SilentlyIgnoredDirectives.Contains(name))
            return null;
        return AstTermRenderer.RenderQuoted(new AtomTerm(name)) + "/" + arity;
    }

    /// <summary>Compiles <paramref name="path"/> to a <see cref="ShmoObject"/>.
    /// The module name defaults to the file's bare name (without
    /// extension) when no <c>:- module(Name).</c> directive is
    /// present.</summary>
    public static ShmoObject CompileFile(string path,
        ShmoBuildMode buildMode = ShmoBuildMode.Release, bool withSource = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        string source = Shumway.Core.TextFile.ReadAllText(path);
        string fallback = Path.GetFileNameWithoutExtension(path);
        var result = TryCompileSource(source, fallback, buildMode,
            includeBaseDir: Path.GetDirectoryName(Path.GetFullPath(path)), withSource: withSource,
            sourceFile: Path.GetFullPath(path));
        if (result.Errors.Count > 0)
        {
            var first = result.Errors[0];
            throw new InvalidOperationException(
                $"{first.Line}:{first.Column}: {first.Message}");
        }
        return result.Object!;
    }

    /// <summary>Compiles <paramref name="source"/> in memory.
    /// <paramref name="moduleNameFallback"/> is the module name when the
    /// source has no <c>:- module/1</c> directive (it is no
    /// longer collapsed to "user"; per-file module identity is what keeps
    /// two module-less files' locals from aliasing). Pass the empty
    /// string for "<c>user</c>" — Shumway's default.</summary>
    /// <param name="withSource">Keep the text in the object in a release
    /// build too, as a debug build keeps it: a bundle linked from it carries
    /// its module's source, and still loads from its bytecode.</param>
    public static ShmoObject CompileSource(string source,
        string moduleNameFallback = "user",
        ShmoBuildMode buildMode = ShmoBuildMode.Release,
        Func<PredicateRef, bool>? clauseFilter = null,
        bool withSource = false,
        IReadOnlyList<string>? libraryDirs = null)
    {
        var result = TryCompileSource(source, moduleNameFallback, buildMode,
            maxErrors: 100, clauseFilter: clauseFilter, withSource: withSource,
            libraryDirs: libraryDirs);
        if (result.Errors.Count > 0)
        {
            var first = result.Errors[0];
            throw new InvalidOperationException(
                $"{first.Line}:{first.Column}: {first.Message}");
        }
        return result.Object!;
    }

    /// <summary>ISO 7.4.2.7 <c>:- include(Spec)</c>: <paramref name="reader"/>
    /// reads the text of the file next, and the result is null; or why it
    /// cannot. A relative name resolves against the directory of the text that
    /// names it, <c>library(Name)</c> on the library search path.</summary>
    private static string? IncludeFailure(ClauseReader reader, Term spec, string? baseDir,
        IReadOnlyList<string>? libraryDirs, Shumway.Compiler.Parsing.PrologFlags flags, string? sourceFile)
    {
        string? dir = reader.IncludedFile is { } including ? Path.GetDirectoryName(including) : baseDir;
        string? file = Shumway.Compiler.Parsing.SourceInclusion.Resolve(spec, dir, name =>
        {
            if (libraryDirs is not null)
                foreach (string libDir in libraryDirs)
                    if (Shumway.Compiler.Parsing.SourceInclusion.Existing(name, libDir) is { } found)
                        return found;
            return null;
        }, out Term? formal);
        if (file is not null)
            formal = Shumway.Compiler.Parsing.SourceInclusion.Cycle(spec, file,
                new List<string?>(reader.IncludedFiles) { sourceFile });
        if (formal is null)
        {
            try
            {
                reader.Include(Shumway.Compiler.Parsing.SourceInclusion.LexerFor(file!, flags), file!);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                formal = new CompoundTerm("permission_error", new Term[]
                    { new AtomTerm("open"), new AtomTerm("source_sink"), spec });
            }
        }
        return $":- include({AstTermRenderer.RenderQuoted(spec)}): "
            + AstTermRenderer.RenderQuoted(Shumway.Compiler.Parsing.SourceInclusion.Ball(formal));
    }

    /// <summary>Compiles <paramref name="source"/> with C-style error
    /// recovery: a <see cref="Shumway.Compiler.Parsing.ParseException"/>
    /// on one clause is captured as an error and the parser resyncs to
    /// the next clause-terminator dot before trying the next one.
    /// Malformed directives (<c>:- public foo.</c>, etc.) are likewise
    /// captured. The result carries every error and — only when zero
    /// errors fired — the resulting <see cref="ShmoObject"/>. Stops
    /// after <paramref name="maxErrors"/> errors (default 100).</summary>
    /// <param name="clauseFilter">Prelude pruning — when non-null,
    /// only clauses whose head indicator satisfies the filter are compiled;
    /// directives are unaffected. Used by the linker to bake a reachability-
    /// reduced prelude.</param>
    /// <param name="libraryDirs">The library search path an
    /// <c>exists_source(library(X))</c> condition is answered from, before the
    /// source's own directory, as the consult compile answers it.</param>
    /// <param name="sourceEncoding">The engine name of the encoding a file this
    /// source includes is read in when no byte order mark or leading
    /// <c>:- encoding/1</c> says otherwise; null for UTF-8.</param>
    public static ShmoCompileResult TryCompileSource(string source,
        string moduleNameFallback = "user",
        ShmoBuildMode buildMode = ShmoBuildMode.Release,
        int maxErrors = 100,
        bool arityCompat = false,
        Func<PredicateRef, bool>? clauseFilter = null,
        string? includeBaseDir = null,
        bool withSource = false,
        IReadOnlyList<string>? libraryDirs = null,
        string? sourceFile = null,
        string? sourceEncoding = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var held = Shumway.Core.AtomTable.HoldCollections();
        Shumway.Builtins.StandardBuiltins.EnsureRegistered();
        // The engine-resident meta-builtins (catch/3, assertz/1,
        // call/N, findall/3, etc.) are normally registered by the
        // PrologEngine constructor. The ShmoCompiler doesn't spin
        // one up, so register them here too — otherwise the WAM
        // compiler doesn't see them as builtins and emits Execute
        // instead of CallBuiltin for those goals. A later runtime
        // (or IL-promoted) dispatch then tries to find them as
        // user predicates and raises existence_error/2.
        MetaBuiltins.EnsureRegistered();

        var errors = new List<ShmoCompileError>();
        var warnings = new List<ShmoCompileError>();
        // `shumway-compile --arity` pre-enables the Arity
        // compatibility mode for the whole file (the in-file
        // set_prolog_flag(arity_compat, _) directive can still flip it).
        var readerFlags = new Shumway.Compiler.Parsing.PrologFlags();
        if (arityCompat) readerFlags.TurnOnArityCompat();
        if (sourceEncoding is not null) readerFlags.DefaultTextEncoding = sourceEncoding;
        // record whether Arity mode was ever on during the
        // compile (the --arity pre-enable, or an in-file
        // set_prolog_flag(arity_compat, true) flip at any point). The
        // resulting ShmoObject carries it so the linker can apply Arity
        // call semantics (undeclared predicate → implicit empty
        // dynamic) to this module's unresolved references.
        bool arityEverOn = arityCompat;
        // Read as the first pass below takes each clause, as the consult reads:
        // an `:- include` that pass keeps has its file read next by this reader
        // (ISO 7.4.2.7, SourceInclusion).
        var reader = new ClauseReader(new Lexer(source), OperatorTable.Default(), readerFlags);
        IEnumerable<Clause> ReadClauses()
        {
            foreach (var entry in reader.ReadAllCollectingErrors(maxErrors))
            {
                arityEverOn |= readerFlags.ArityCompat;
                if (entry.IsError)
                    errors.Add(new ShmoCompileError(
                        entry.File is null ? entry.ErrorMessage! : WithoutPosition(entry),
                        entry.ErrorPosition.Line, entry.ErrorPosition.Column, entry.File));
                else if (entry.Clause is not null)
                    yield return entry.Clause;
            }
            arityEverOn |= readerFlags.ArityCompat;
        }

        // An included file's diagnostic names the file apart, so its text
        // does not repeat the position.
        static string WithoutPosition(ClauseOrError entry)
        {
            string prefix = $"{entry.ErrorPosition.Line}:{entry.ErrorPosition.Column}: ";
            return entry.ErrorMessage!.StartsWith(prefix, StringComparison.Ordinal)
                ? entry.ErrorMessage[prefix.Length..]
                : entry.ErrorMessage;
        }

        // First pass: walk raw (untransformed) clauses to read
        // directives (so we know which predicates are dynamic) and
        // collect the raw bodies. We need the raw bodies for two
        // reasons:
        //
        //   1. a `:- dynamic foo/N.` clause must be
        //      serialised raw to DynamicSeeds, because the engine's
        //      SetupQueryFromTerm runs DcgTransform / MetaTransform /
        //      PhraseTransform on _dynamicClauses again — mirroring
        //      what ConsultString does at line 4022. Pre-transforming
        //      here would double-apply.
        //
        //   2. Local-pred call-graph edges from inside catch / findall /
        //      etc. need to be visible — CollectCalls descends into
        //      meta-builtin goal args so the raw body still
        //      enumerates everything reachable.
        // the fallback (the file's base name when compiling a
        // file, "user" for bare in-memory sources) is the module name when
        // no `:- module/1` directive is present. The forcing of
        // PrologEngine.DefaultModuleName here made every module-less file
        // compile as module "user": two such files could never be linked
        // together (duplicate_module), and their locals would have aliased
        // (`user$helper`) even if the linker had allowed it. The consumers
        // this was protecting — dynamic-seed rehydration's
        // ModuleRewrite context and the bundle-local-fid feed — are now
        // per-entry-module-aware (see PrologEngine.LoadEntryFromBytecode +
        // SetupQueryFromTerm's _dynamicSeedModule attribution).
        string moduleName = string.IsNullOrEmpty(moduleNameFallback)
            ? PrologEngine.DefaultModuleName
            : moduleNameFallback;
        var publicSet = new HashSet<PredicateRef>();
        var dynamicSet = new HashSet<PredicateRef>();
        var multifileSet = new HashSet<PredicateRef>();
        var nativeSet = new HashSet<PredicateRef>();
        // ADR-038 — export-qualified module state (a `:- module(Name, [Exports])`
        // source), its library dependencies, and the resolved import table.
        bool isExportQualified = false;
        var exportSet = new HashSet<PredicateRef>();
        var libraryDeps = new List<ShmoLibraryDep>();
        var importEntries = new List<ShmoImportEntry>();
        // ADR-075, decision 3 — the library bundles the source attaches.
        var dynamicLibraries = new List<string>();
        var ensureLinked = new List<PredicateRef>();
        var tabledSet = new HashSet<PredicateRef>();
        var qualifiedRefs = new List<QualifiedPredicateRef>();
        var rawClauses = new List<Clause>();
        // ADR-022 — accumulate the raw text of every `:- c` region (carried as a
        // synthetic `'$native_decls'(Text)` directive) so CompileFromParts can
        // build the C symbol table for native-block type inference.
        var nativeDecls = new System.Text.StringBuilder();
        // Collect the `:- op/3` definitions this
        // source executed (ClauseReader already applied them to the parse
        // table in-place; here we record them, in source order and with
        // list-name forms expanded) so they travel .shmo → .shum and
        // LoadBundle replays them into the runtime operator table.
        var operatorDefs = new List<ShmoOperatorDef>();
        // The `:- set_prolog_flag/2` directives, in source order, for the
        // load to apply as the consult does.
        var flagSettings = new List<ShmoFlagSetting>();
        // ADR-056: this file's meta_predicate declarations, so its module
        // qualifies the closures it passes to them.
        var fileMetaTemplates = new Dictionary<int, Term>();
        // The `:- initialization/1` goals, in source order: the bundle's load
        // runs them, as a compiled program runs them when it starts.
        var initializationGoals = new List<Term>();
        var goalsLeftOut = new List<string>();
        // Conditional compilation keeps the clauses the consult keeps: the
        // same conditions, asked of what this file has read so far.
        var conditionFlags = new Shumway.Compiler.Parsing.PrologFlags { ArityCompat = arityCompat };
        if (arityCompat)
            ConditionalCompilation.NoteFlag(conditionFlags, new AtomTerm("arity_compat"), new AtomTerm("true"));
        SourcePosition conditionAt = default;
        var conditional = new ConditionalCompilation(new ConditionContext(
            conditionFlags,
            PredicateKnown: (name, arity) =>
            {
                var pi = new PredicateRef(name, arity);
                if (dynamicSet.Contains(pi) || multifileSet.Contains(pi)) return true;
                foreach (var cl in rawClauses)
                    if (TryExtractHead(cl) is { } h && h.Equals(pi)) return true;
                return false;
            },
            Prelude: (name, arity) => PreludePublics.Value.Contains(new PredicateRef(name, arity)),
            // As the consult: a multifile predicate is dynamic.
            Dynamic: (name, arity) => dynamicSet.Contains(new PredicateRef(name, arity))
                || multifileSet.Contains(new PredicateRef(name, arity)),
            Multifile: (name, arity) => multifileSet.Contains(new PredicateRef(name, arity)),
            // As the consult compile (ShmoViaConsult): the search path, then
            // the source's own directory.
            LibraryKnown: name => (libraryDirs is not null && LibrarySearchPath.Has(libraryDirs, name))
                || (includeBaseDir is not null && LibrarySearchPath.Has(new[] { includeBaseDir }, name)),
            FileExists: name => File.Exists(Path.GetFullPath(name)),
            Unsupported: cond => warnings.Add(ShmoCompileError.At(
                $"unsupported :- if/elif condition ({cond}) treated as false: "
                + "a consult runs it as a goal, and so does compiling with --consult", conditionAt))));

        // The reader applies some directives as it reads them: not one in a
        // branch this pass skips.
        reader.Including = () => conditional.Including;
        void IfLeftOpen(string? file, int open)
            => warnings.Add(new ShmoCompileError(
                "ends with " + (open == 1 ? "an ':- if'" : $"{open} ':- if'")
                + " that no ':- endif' closes; closed at its end", 0, 0, file));
        foreach (var clause in ReadClauses())
        {
            conditional.LeaveEndedIncludes(reader.IncludedFiles.Count, IfLeftOpen);
            if (clause.Kind == ClauseKind.Directive
                && clause.Term is CompoundTerm { Functor: ":-", Args: [var conditionBody] })
            {
                conditionAt = clause.Position;
                if (conditional.TryConsume(conditionBody))
                {
                    if (conditional.Unmatched is { } word)
                        warnings.Add(new ShmoCompileError(
                            $"':- {word}' with no ':- if' open before it; it is ignored",
                            clause.Position.Line, clause.Position.Column, reader.IncludedFile));
                    continue;
                }
            }
            if (!conditional.Including) continue;
            // ISO 7.4.2.7: the directive stands for the text of its file.
            if (Shumway.Compiler.Parsing.SourceInclusion.IsIncludeDirective(clause, out Term includeSpec))
            {
                string? including = reader.IncludedFile;
                int filesBefore = reader.IncludedFiles.Count;
                if (IncludeFailure(reader, includeSpec, includeBaseDir, libraryDirs, readerFlags, sourceFile) is { } why)
                    errors.Add(new ShmoCompileError(why, clause.Position.Line, clause.Position.Column, including));
                else if (reader.IncludedFiles.Count > filesBefore)
                    conditional.EnterInclude(reader.IncludedFiles.Count, reader.IncludedFile!);
                continue;
            }
            if (clause.Kind == ClauseKind.Directive
                && clause.Term is CompoundTerm d
                && d.Functor == ":-" && d.Args.Length == 1)
            {
                if (d.Args[0] is CompoundTerm { Functor: "initialization", Args: [var initGoal] })
                {
                    initializationGoals.Add(initGoal);
                    continue;
                }
                if (d.Args[0] is CompoundTerm { Functor: "meta_predicate", Args.Length: 1 } metaDir)
                    ModuleRewrite.RecordMetaTemplate(fileMetaTemplates, metaDir.Args[0]);
                if (d.Args[0] is CompoundTerm nd && nd.Functor == "$native_decls"
                    && nd.Args.Length is 1 or 2 && nd.Args[0] is StringTerm ndText)
                {
                    nativeDecls.Append(ndText.Content).Append('\n');
                    if (nd.Args.Length == 2)
                        warnings.Add(ShmoCompileError.At(
                            Shumway.Compiler.Parsing.ClauseReader.UnclosedNativeSection, clause.Position));
                    continue;
                }
                if (d.Args[0] is CompoundTerm { Functor: "set_prolog_flag", Args: [AtomTerm spfFlag, var spfValue] }
                    && spfValue is AtomTerm or IntTerm)
                {
                    flagSettings.Add(new ShmoFlagSetting(spfFlag.Name,
                        AstTermRenderer.RenderQuoted(spfValue)));
                    ConditionalCompilation.NoteFlag(conditionFlags, spfFlag, spfValue);
                }
                if (d.Args[0] is CompoundTerm { Functor: "op", Args.Length: 3 } opDir
                    && opDir.Args[0] is IntTerm opPrio
                    && opDir.Args[1] is AtomTerm opType)
                {
                    // Single atom or the conventional list-of-names form.
                    Term names = opDir.Args[2];
                    if (names is AtomTerm single)
                        operatorDefs.Add(new ShmoOperatorDef(
                            (int)opPrio.Value, opType.Name, single.Name));
                    else
                        while (names is CompoundTerm { Functor: ".", Args.Length: 2 } cons)
                        {
                            if (cons.Args[0] is AtomTerm nm)
                                operatorDefs.Add(new ShmoOperatorDef(
                                    (int)opPrio.Value, opType.Name, nm.Name));
                            names = cons.Args[1];
                        }
                    // Fall through to ProcessDirective/warning path? No —
                    // op/3 is fully handled (parse-time by ClauseReader,
                    // persistence here); nothing else to do.
                    continue;
                }
                // ADR-038 — `:- module(Name, [Exports])` (two-arg) is an
                // export-qualified module: every predicate is mangled Name$x (so
                // publicSet stays empty and ModuleRewrite mangles them all) and the
                // export list is the importable surface.
                if (d.Args[0] is CompoundTerm { Functor: "module", Args.Length: 2 } modDir
                    && modDir.Args[0] is AtomTerm exqName)
                {
                    moduleName = exqName.Name;
                    isExportQualified = true;
                    foreach (var spec in ReadPiListLenient(modDir.Args[1]))
                        exportSet.Add(spec);
                    // ADR-046 — op(P,T,N) entries of the export list persist
                    // with a '*' suffix on the type: Exported (installed into
                    // an importer's layer / advertised at LoadBundle), vs the
                    // module's private ops from bare `:- op` directives.
                    Term exCursor = modDir.Args[1];
                    while (exCursor is CompoundTerm { Functor: ".", Args: [var exEl, var exRest] })
                    {
                        if (exEl is CompoundTerm { Functor: "op",
                                Args: [IntTerm xp, AtomTerm xt, var xn] })
                        {
                            if (xn is AtomTerm xa)
                                operatorDefs.Add(new ShmoOperatorDef(
                                    (int)xp.Value, xt.Name + "*", xa.Name));
                            else
                                while (xn is CompoundTerm { Functor: ".", Args: [AtomTerm xe, var xr] })
                                {
                                    operatorDefs.Add(new ShmoOperatorDef(
                                        (int)xp.Value, xt.Name + "*", xe.Name));
                                    xn = xr;
                                }
                        }
                        exCursor = exRest;
                    }
                    continue;
                }
                // ADR-075, decision 3 — `:- ensure_loaded(bundle(X))` attaches the
                // library X.shum: recorded for the linker, which links against
                // it as against a --dynlib.
                if (d.Args[0] is CompoundTerm { Functor: "ensure_loaded",
                        Args: [CompoundTerm { Functor: "bundle", Args: [AtomTerm attached] }] })
                {
                    if (!dynamicLibraries.Contains(attached.Name)) dynamicLibraries.Add(attached.Name);
                    continue;
                }
                // ADR-038 — `:- use_module(library(X))` / `…, [Filter]`. Record the
                // dependency for the linker; for a filtered file import, resolve the
                // import table now (lib name = module name) so ModuleRewrite mangles
                // the importer's calls to X$pred.
                // `:- ensure_loaded(library(X))` is the same load as use_module/1;
                // ensure_loaded of a file name is not, and stays a goal.
                if (d.Args[0] is CompoundTerm { Functor: "use_module" or "ensure_loaded" } umDir
                    && (umDir.Functor == "use_module"
                        ? umDir.Args.Length is 1 or 2
                        : umDir.Args is [CompoundTerm { Functor: "library", Args.Length: 1 }])
                    && TryReadLibrarySpec(umDir.Args[0], out string libName, out bool baked))
                {
                    List<PredicateRef>? filter = null;
                    if (umDir.Args.Length == 2)
                    {
                        List<(string Name, int Arity)> imports;
                        try
                        {
                            imports = ConsultPipeline.DirectiveImportList("use_module/2", umDir.Args[1]);
                        }
                        catch (InvalidOperationException ex)
                        {
                            errors.Add(new ShmoCompileError(ex.Message,
                                clause.Position.Line, clause.Position.Column));
                            continue;
                        }
                        filter = new List<PredicateRef>(imports.Count);
                        foreach (var (name, arity) in imports)
                            filter.Add(new PredicateRef(name, arity));
                    }
                    libraryDeps.Add(new ShmoLibraryDep(libName, filter, baked));
                    // /2 imports are resolved from the source alone (the filter is
                    // the list of imported indicators) — the compiler never needs
                    // the library. /1 (import-all) is resolved by the linker, which
                    // has the library's export surface; the compiler only records
                    // the dependency here.
                    if (!baked && filter is not null)
                        foreach (var p in filter)
                            importEntries.Add(new ShmoImportEntry(p, libName));
                    continue;
                }
                try
                {
                    ProcessDirective(
                        readerFlags.ArityCompat && InterpExtrnAsDynamic(d.Args[0]) is { } interp
                            ? interp : d.Args[0],
                        ref moduleName,
                        publicSet, dynamicSet, multifileSet, ensureLinked,
                        tabledSet, nativeSet);
                }
                catch (InvalidOperationException ex)
                {
                    errors.Add(ShmoCompileError.At(ex.Message, clause.Position));
                }
                // arity_compat only: an unrecognised
                // directive is a warning, not an error — Arity sources
                // carry directives (`:- extrn ...`, `:- disable_*`)
                // with no Shumway meaning; compilation continues.
                // readerFlags reflects in-file set_prolog_flag flips.
                if (RefusedArithmeticOption(d.Args[0]) is { } refused)
                    errors.Add(ShmoCompileError.At(refused, clause.Position));
                else if (readerFlags.ArityCompat)
                {
                    string dirName = d.Args[0] switch
                    {
                        AtomTerm dirAtom => dirAtom.Name,
                        CompoundTerm dirComp => dirComp.Functor,
                        _ => "",
                    };
                    if (dirName.Length > 0
                        && !RecognizedDirectives.Contains(dirName)
                        && !SilentlyIgnoredDirectives.Contains(dirName))
                        warnings.Add(ShmoCompileError.At(
                            $"unknown directive '{dirName}' ignored (arity_compat)",
                            clause.Position));
                }
                else if (GoalNotRun(d.Args[0]) is { } notRun)
                {
                    goalsLeftOut.Add(notRun);
                    warnings.Add(ShmoCompileError.At(
                        $"directive {notRun} is ignored by file-at-a-time compilation: "
                        + "run it from initialization/1, or compile with --consult",
                        clause.Position));
                }
                continue;
            }
            // prelude pruning: drop clauses whose head the
            // filter rejects (directives were handled above and always run).
            if (clauseFilter is not null
                && TryExtractHead(clause) is { } head
                && !clauseFilter(head))
                continue;
            rawClauses.Add(clause);
        }
        conditional.LeaveEndedIncludes(0, IfLeftOpen);
        if (conditional.CloseAtEnd() is > 0 and var openAtEnd) IfLeftOpen(null, openAtEnd);
        if (errors.Count >= maxErrors)
            return new ShmoCompileResult(null, errors, warnings);
        if (errors.Count > 0)
            return new ShmoCompileResult(null, errors, warnings) { GoalsLeftOut = goalsLeftOut };

        // ADR-040 (Arity amendment): a module compiled under
        // arity_compat imports library(arity_compat). The engine has the library, so
        // the import is resolved here and the linker has nothing to compile
        // again; a name the module imported itself stays that import.
        if (arityEverOn && moduleName != LibraryBundles.Arity)
        {
            var arityExports = LibraryBundles.ExportsOf(LibraryBundles.Arity);
            foreach (var export in arityExports)
            {
                // What the module defines public or dynamic is the program's.
                if (publicSet.Contains(export) || dynamicSet.Contains(export)) continue;
                bool imported = false;
                foreach (var entry in importEntries)
                    if (entry.Pred == export) { imported = true; break; }
                if (!imported) importEntries.Add(new ShmoImportEntry(export, LibraryBundles.Arity));
            }
            libraryDeps.Add(new ShmoLibraryDep(LibraryBundles.Arity, arityExports, Baked: true));
        }

        var compiled = CompileFromParts(
            moduleName,
            source, rawClauses, publicSet, dynamicSet, ensureLinked,
            qualifiedRefs, buildMode, errors, warnings, arityEverOn, tabledSet,
            nativeDecls.Length > 0 ? nativeDecls.ToString() : null, nativeSet,
            operatorDefs, multifileSet,
            isExportQualified: isExportQualified, exports: exportSet,
            imports: importEntries, libraryDeps: libraryDeps,
            dynamicLibraries: dynamicLibraries,
            flagSettings: flagSettings,
            initializationGoals: initializationGoals,
            keepSource: withSource,
            metaArgSpec: (fid, local) => fileMetaTemplates.TryGetValue(fid, out Term? t)
                ? ModuleRewrite.MetaArgSpecOfTemplate(t,
                    system: Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _))
                : ModuleRewrite.DefaultMetaArgSpec(fid, local),
            metaPredicates: fileMetaTemplates.Values.ToList());
        compiled.GoalsLeftOut = goalsLeftOut;
        return compiled;
    }

    /// <summary>the compile back-half, shared by
    /// <see cref="TryCompileSource"/> (after its parse + directive pass) and the
    /// linker's cross-module unfold recompile (which reconstructs the inputs
    /// from a V4 <c>.shmo</c>'s metadata + <c>ClauseTerms</c>/<c>DynamicSeeds</c>
    /// and re-enters here with rewritten clauses). <paramref name="moduleName"/>
    /// is the resolved runtime module name (the `:- module/1` directive's
    /// argument, else the per-file fallback).
    /// <paramref name="qualifiedRefs"/> is appended to by the call-graph
    /// walk.</summary>
    internal static ShmoCompileResult CompileFromParts(
        string moduleName,
        string source,
        List<Clause> rawClauses,
        HashSet<PredicateRef> publicSet,
        HashSet<PredicateRef> dynamicSet,
        List<PredicateRef> ensureLinked,
        List<QualifiedPredicateRef> qualifiedRefs,
        ShmoBuildMode buildMode,
        List<ShmoCompileError> errors,
        List<ShmoCompileError>? warnings = null,
        bool arityCompat = false,
        HashSet<PredicateRef>? tabledSet = null,
        string? nativeDecls = null,
        HashSet<PredicateRef>? nativeSet = null,
        IReadOnlyList<ShmoOperatorDef>? operatorDefs = null,
        HashSet<PredicateRef>? multifileSet = null,
        bool isExportQualified = false,
        IReadOnlyCollection<PredicateRef>? exports = null,
        IReadOnlyList<ShmoImportEntry>? imports = null,
        IReadOnlyList<ShmoLibraryDep>? libraryDeps = null,
        IReadOnlyList<string>? dynamicLibraries = null,
        string? dialect = null,
        Func<int, string?, int[]?>? metaArgSpec = null,
        Func<string, string, int, string?>? qualifiedResolver = null,
        Func<int, bool>? isVisibleGlobal = null,
        Func<string, bool>? sourceOwnsDynamics = null,
        IReadOnlyList<ShmoFlagSetting>? flagSettings = null,
        IReadOnlyList<Term>? initializationGoals = null,
        bool keepSource = false,
        IReadOnlyList<Term>? metaPredicates = null,
        bool knewItsCallees = false,
        IReadOnlyList<ShmoNativeBlock>? compiledNativeBlocks = null)
    {
        // A clause for a predicate the prelude declares dynamic is a dynamic
        // clause here too (what the live consult does through its store),
        // never a static predicate shadowing the declaration; only the
        // predicates this source actually has clauses for join, so an
        // object does not claim to define every prelude hook.
        if (moduleName != Prelude.ModuleName)
            foreach (var clause in rawClauses)
                if (TryExtractHead(clause) is { } h && Prelude.DynamicDeclarations.Contains(h))
                    dynamicSet.Add(h);

        // ADR-077: a tabled predicate that is dynamic, or multifile, is the
        // clause that calls the evaluation; its clauses are those of its
        // kept name, which is the dynamic one, as a consult has it.
        HashSet<int>? tabledDynamic = null;
        if (tabledSet is { Count: > 0 })
        {
            HashSet<PredicateRef>? keptHeads = null;
            foreach (var t in tabledSet)
            {
                if (!dynamicSet.Remove(t)) continue;
                var kept = new PredicateRef(Shumway.Core.GeneratedNames.TableBase + t.Name, t.Arity);
                dynamicSet.Add(kept);
                if (multifileSet?.Remove(t) == true) multifileSet.Add(kept);
                (keptHeads ??= new()).Add(t);
                (tabledDynamic ??= new()).Add(Shumway.Core.FunctorTable.Intern(
                    Shumway.Core.AtomTable.Intern(t.Name, permanent: true).Id, t.Arity));
            }
            if (keptHeads is not null)
            {
                var renamed = new List<Clause>(rawClauses.Count);
                foreach (var clause in rawClauses)
                    renamed.Add(clause.Kind is ClauseKind.Fact or ClauseKind.Rule
                        && TryExtractHead(clause) is { } h && keptHeads.Contains(h)
                        ? new Clause(clause.Kind, ConsultPipeline.WithHead(clause.Term,
                            Shumway.Core.GeneratedNames.TableBase + h.Name), clause.Position)
                        : clause);
                rawClauses = renamed;
            }
        }

        // Partition raw clauses: dynamic-head ones become DynamicSeeds
        // (raw), the rest go through the same DcgTransform +
        // MetaTransform + PhraseTransform pipeline ConsultString uses.
        // Helper clauses MetaTransform adds (catch's first arg becomes
        // a separate `$shum_catchgoal_N/M` clause, etc.) end up in the
        // static set — they're synthetic, never dynamic.
        // ADR-024 — drop the Arity term-interface predicates' source clauses (the
        // builtins provide them), whose native blocks are never compiled, and a
        // public or dynamic definition of a builtin (ADR-059, amendment of
        // 2026-12-07). Must run before the native transform below. Gated on
        // arity_compat.
        if (arityCompat)
        {
            var droppedBuiltins = new List<(string Name, int Arity)>();
            rawClauses = ReftypeInterface.DropInterfaceClauses(rawClauses,
                (name, arity) => !publicSet.Contains(new PredicateRef(name, arity))
                    && !dynamicSet.Contains(new PredicateRef(name, arity)),
                droppedBuiltins);
            foreach (var (name, arity) in droppedBuiltins)
            {
                (warnings ??= new List<ShmoCompileError>()).Add(new ShmoCompileError(
                    $"redefinition of builtin {name}/{arity} ignored (arity_compat)", 0, 0));
                // Nothing of the module's is left under the name: it is not
                // the module's to declare.
                publicSet.Remove(new PredicateRef(name, arity));
                dynamicSet.Remove(new PredicateRef(name, arity));
            }
        }
        // After the arity rule, which reads the declarations to tell the
        // module's own names from the program's.
        if (moduleName != Prelude.ModuleName)
            rawClauses = DropRefusedDefinitions(rawClauses, publicSet, dynamicSet, multifileSet,
                arityCompat, isExportQualified, dialect, ref warnings);

        // ADR-022 — embedded native blocks. Rewrite each `$native_goal(Text)` to
        // the portable `'$native_run'('$nb$mod$i', Vars)` dispatch and collect the
        // per-block marshalling data, before partitioning — so a `:- dynamic` /
        // `:- visible` predicate whose source clauses use native code is handled
        // too: its rewritten clause (carrying `$native_run`, a normal builtin) goes
        // to the dynamic seeds and runs the block via the engine's block table
        // exactly as a static clause does (declaring a predicate dynamic is about
        // assert/retract, not about whether its source clauses can compile).
        // Interop resolution is not validated here (the interop class isn't known
        // at compile time) — it is enforced at run time when a block executes (an
        // unresolved call throws) and at link time by `--foreign-dll`.
        // An object's clauses already call its blocks by name: compiled again,
        // the module keeps the blocks they name.
        var blocks = new List<ShmoNativeBlock>(compiledNativeBlocks ?? Array.Empty<ShmoNativeBlock>());
        if (NativeTransform.HasNativeBlock(rawClauses))
        {
            var cDecls = string.IsNullOrEmpty(nativeDecls)
                ? new List<Shumway.Compiler.NativeC.CDecl>()
                : Shumway.Compiler.NativeC.CParser.ParseDeclarations(nativeDecls!);
            try
            {
                rawClauses = NativeTransform.Apply(rawClauses, cDecls,
                    resolveInterop: null,
                    (name, vars, _, scalars, rawText) =>
                        blocks.Add(new ShmoNativeBlock(name, rawText, vars, scalars)),
                    "$nb$" + moduleName + "$");
            }
            catch (NativeBlockCompileException ex)
            {
                errors.Add(new ShmoCompileError(ex.Message, ex.Line, ex.Column));
                return new ShmoCompileResult(null, errors, warnings);
            }
            catch (InvalidOperationException ex)
            {
                errors.Add(new ShmoCompileError(ex.Message, 0, 0));
                return new ShmoCompileResult(null, errors, warnings);
            }
        }

        var dynamicSeedAccum = new Dictionary<PredicateRef, List<byte[]>>();
        // ADR-023 priming — the raw clauses of each `:- dynamic`/`:- visible`
        // predicate, kept as terms so a static-style WAM/IL snapshot can be
        // compiled for them (dumped via --dump-wam/--dump-il, IL-bakeable). The
        // seeds above stay the mutable truth; the snapshot is the from-the-first-
        // call form the engine evicts on the first mutation.
        var dynamicClauseAccum = new Dictionary<PredicateRef, List<Clause>>();
        var staticInput = new List<Clause>(rawClauses.Count);
        // The dynamic predicates with single-sided rules in the text: the
        // rules are compiled as written, and the predicate takes no asserted
        // clause (the loader is told through its seed).
        HashSet<PredicateRef>? singleSided = null;
        foreach (var clause in rawClauses)
        {
            if (clause.Term is CompoundTerm { Functor: "=>", Args.Length: 2 } ssu)
            {
                Term ruleHead = ssu.Args[0] is CompoundTerm { Functor: ",", Args.Length: 2 } guarded
                    ? guarded.Args[0] : ssu.Args[0];
                PredicateRef? ruleOf = ruleHead switch
                {
                    AtomTerm at => new PredicateRef(at.Name, 0),
                    CompoundTerm ct => new PredicateRef(ct.Functor, ct.Args.Length),
                    _ => null,
                };
                if (ruleOf is { } sided && dynamicSet.Contains(sided))
                    (singleSided ??= new HashSet<PredicateRef>()).Add(sided);
            }
            PredicateRef? head = TryExtractHead(clause);
            if (head is not null && dynamicSet.Contains(head.Value))
            {
                if (!dynamicSeedAccum.TryGetValue(head.Value, out var seedList))
                {
                    seedList = new List<byte[]>();
                    dynamicSeedAccum[head.Value] = seedList;
                    dynamicClauseAccum[head.Value] = new List<Clause>();
                }
                seedList.Add(TermCodec.EncodeClause(clause));
                dynamicClauseAccum[head.Value].Add(clause);
            }
            else
            {
                staticInput.Add(clause);
            }
        }

        // ADR-077: a tabled predicate keeps its clauses under
        // '$shum_tbase$p'/N and becomes one clause that calls the evaluation,
        // as a consult does. The object's bytecode, and the clause terms the
        // linker reads, carry that form. Nothing is made public for it.
        if (tabledSet is { Count: > 0 })
        {
            var tabledFids = new HashSet<int>();
            foreach (var t in tabledSet)
                tabledFids.Add(Shumway.Core.FunctorTable.Intern(
                    Shumway.Core.AtomTable.Intern(t.Name, permanent: true).Id, t.Arity));
            staticInput = ConsultPipeline.TransformTabledPredicates(staticInput, tabledFids, moduleName,
                always: tabledDynamic);
        }

        // Now apply the static-pipeline transforms. These may add
        // synthetic helper clauses (MetaTransform extracts catch's
        // protected goal, ; / -> branches, etc. into helper preds).
        // module-local meta-wrapper unfold first (see
        // MetaWrapperUnfold): staticInput excludes dynamic-head clauses,
        // so any detected wrapper is immutable.
        // the pipeline is split at the MetaTransform
        // boundary: preMeta (post-unfold, post-DCG, pre-MetaTransform)
        // is the last stage where meta-call structure is still visible
        // (MetaTransform's rewrite turns `call(g(X))` into a
        // direct `g(X)` and inlines findall/bagof/... goals into
        // helper bodies). The DIRECT-vs-META edge marking walks
        // preMeta; the call-graph edges still walk the fully
        // transformed clauses below, unchanged.
        // ADR-037 — lower `Head => Body` (SsuRule) first, mirroring
        // ClausePipeline's SSU→DCG→Meta order. The consult path stores raw
        // SsuRule/DcgRule clauses in the manifest (lowering happens only for the
        // engine's own bytecode), so a re-compile from those parts (ShmoViaConsult,
        // the linker) must re-run the lowering or ClauseCompiler hits an
        // `Unknown clause kind: SsuRule`. SsuTransform is a no-op on non-`=>`
        // clauses, so this is safe for already-lowered input too.
        var lowered = SsuTransform.Apply(staticInput).ToList();
        var preMeta = DcgTransform.Apply(MetaWrapperUnfold.Apply(lowered),
            failFast: buildMode != ShmoBuildMode.Debuggable);
        bool arityCuts = arityCompat && !isExportQualified;
        bool prevCuts = MetaTransform.CutsReachTheClause;
        MetaTransform.CutsReachTheClause = arityCuts;
        List<Clause> clauses;
        try { clauses = PhraseTransform.Apply(MetaTransform.Apply(preMeta)); }
        finally { MetaTransform.CutsReachTheClause = prevCuts; }

        // module-wide direct / meta reference sets. A
        // target lands in metaRefs when referenced from inside a
        // meta-call argument, in directRefs when referenced as a plain
        // body goal; an edge's IsMeta = metaRefs ∧ ¬directRefs (see
        // ShmoCallEdge). Dynamic-head clauses' raw bodies are walked
        // too, mirroring the edge walk below.
        var metaRefs = new HashSet<PredicateRef>();
        var directRefs = new HashSet<PredicateRef>();
        foreach (var clause in preMeta)
        {
            if (TryExtractHead(clause) is null) continue;
            MarkCalls(ExtractBody(clause), inMeta: false, metaRefs, directRefs);
        }
        foreach (var rawClause in rawClauses)
        {
            PredicateRef? rawHead = TryExtractHead(rawClause);
            if (rawHead is null || !dynamicSet.Contains(rawHead.Value)) continue;
            MarkCalls(ExtractBody(rawClause), inMeta: false, metaRefs, directRefs);
        }

        var assertedSet = new HashSet<PredicateRef>();
        foreach (var clause in preMeta)
            if (TryExtractHead(clause) is not null) CollectAsserted(ExtractBody(clause), assertedSet);
        foreach (var rawClause in rawClauses)
            if (TryExtractHead(rawClause) is { } assertingHead && dynamicSet.Contains(assertingHead))
                CollectAsserted(ExtractBody(rawClause), assertedSet);
        // In one order whatever the set's: the object's bytes are its build's.
        var asserted = new List<PredicateRef>(assertedSet);
        asserted.Sort((x, y) =>
        {
            int byName = string.CompareOrdinal(x.Name, y.Name);
            return byName != 0 ? byName : x.Arity.CompareTo(y.Arity);
        });

        var definedOrder = new List<PredicateRef>();
        var definedSet = new HashSet<PredicateRef>();
        var callGraph = new Dictionary<PredicateRef, HashSet<PredicateRef>>();
        var staticClauses = new List<Clause>(clauses.Count);

        // Static clauses' call graph: walk transformed bodies (so
        // MetaTransform-emitted helper-call references show up in
        // the graph).
        foreach (var clause in clauses)
        {
            PredicateRef? head = TryExtractHead(clause);
            if (head is null)
            {
                staticClauses.Add(clause);
                continue;
            }
            if (definedSet.Add(head.Value))
                definedOrder.Add(head.Value);
            if (!callGraph.TryGetValue(head.Value, out var edges))
            {
                edges = new HashSet<PredicateRef>();
                callGraph[head.Value] = edges;
            }
            Term body = ExtractBody(clause);
            CollectCalls(body, edges, qualifiedRefs);
            staticClauses.Add(clause);
        }

        // Dynamic clauses' call graph: walk raw bodies, since that's
        // what the linker needs to know about. The engine's runtime
        // MetaTransform will produce the same helper-call edges then,
        // but the linker can't see across that boundary yet so we
        // walk the user-visible callees only. CollectCalls already
        // descends into catch / findall / etc., so this
        // surfaces blint_version, blint_exit, etc. from a body like
        // `main :- catch((blint_version(V), ...), E, ...).`.
        foreach (var (head, encodedList) in dynamicSeedAccum)
        {
            if (definedSet.Add(head))
                definedOrder.Add(head);
            if (!callGraph.TryGetValue(head, out var edges))
            {
                edges = new HashSet<PredicateRef>();
                callGraph[head] = edges;
            }
        }
        foreach (var rawClause in rawClauses)
        {
            PredicateRef? head = TryExtractHead(rawClause);
            if (head is null || !dynamicSet.Contains(head.Value)) continue;
            Term body = ExtractBody(rawClause);
            CollectCalls(body, callGraph[head.Value], qualifiedRefs);
        }

        // A :- dynamic declaration with no clauses still counts as
        // defined (with visibility=Dynamic) — the linker uses it to
        // satisfy references.
        foreach (var d in dynamicSet)
        {
            if (definedSet.Add(d))
                definedOrder.Add(d);
            if (!callGraph.ContainsKey(d))
                callGraph[d] = new HashSet<PredicateRef>();
        }

        var defined = new List<ShmoDefinedPredicate>(definedOrder.Count);
        foreach (var p in definedOrder)
        {
            var vis = dynamicSet.Contains(p)
                ? PredicateVisibility.Dynamic
                : publicSet.Contains(p)
                    ? PredicateVisibility.Public
                    : PredicateVisibility.Local;
            defined.Add(new ShmoDefinedPredicate(p, vis));
        }

        // apply ModuleRewrite so the .shmo's bytecode is
        // runtime-ready — every local-functor head and call site
        // carries the same `module$name` mangling SetupQueryFromTerm
        // would apply at consult time. Without this the bytecode
        // references bare ids that don't match what the engine wires
        // for dispatch, and the LoadBundle precompiled-cache
        // substitution has to stay disabled (PrologEngine.cs:2003-
        // 2017). With it, the .shmo bytecode is byte-identical to
        // what ConsultString produces and the source-less LoadBundle
        // path can plug the predicates directly into the static link
        // region without re-consulting source.
        var publicFids = new HashSet<int>();
        foreach (var p in publicSet)
            publicFids.Add(Shumway.Core.FunctorTable.Intern(
                Shumway.Core.AtomTable.Intern(p.Name, permanent: true).Id, p.Arity));
        var dynamicFids = new HashSet<int>();
        foreach (var d in dynamicSet)
            dynamicFids.Add(Shumway.Core.FunctorTable.Intern(
                Shumway.Core.AtomTable.Intern(d.Name, permanent: true).Id, d.Arity));
        var localFids = new HashSet<int>();
        foreach (var p in definedOrder)
        {
            int fid = Shumway.Core.FunctorTable.Intern(
                Shumway.Core.AtomTable.Intern(p.Name, permanent: true).Id, p.Arity);
            if (!publicFids.Contains(fid)) localFids.Add(fid);
        }
        // The mangling context uses the resolved runtime module name (the
        // directive's argument, else the per-file fallback),
        // matching what the engine applies when it loads the entry: the
        // source-carrying LoadBundle path consults under the entry's module
        // name, and the source-less path's dynamic-seed rehydration rewrites
        // under the same name via _dynamicSeedModule.
        // ADR-038 — the import table for ModuleRewrite: a bare imported functor id
        // → its source module, so an importer's call to `p` mangles to `Source$p`
        // in the emitted bytecode (matching the runtime resolution).
        var importFidMap = new Dictionary<int, string>();
        if (imports is not null)
            foreach (var imp in imports)
                importFidMap[Shumway.Core.FunctorTable.Intern(
                    Shumway.Core.AtomTable.Intern(imp.Pred.Name, permanent: true).Id,
                    imp.Pred.Arity)] = imp.Source;
        // ADR-038 (amendment): an export-qualified module compiled with
        // arity_compat off owns its dynamics, named Module$p in the bytecode
        // and keyed so in the store when the object loads; the object itself
        // names them bare, as it names the module's locals.
        Func<int, string?, int[]?> metaSpec = metaArgSpec ?? ModuleRewrite.DefaultMetaArgSpec;
        if (arityCompat)
        {
            // ADR-059 (Arity amendment): a call to a predicate the
            // module defines passes its closures as written, public ones too:
            // the clauses that receive them run in this module, and a
            // template the prelude declared for its own predicate of the name
            // does not describe the program's.
            var own = new HashSet<int>();
            foreach (var p in publicSet)
                own.Add(Shumway.Core.FunctorTable.Intern(
                    Shumway.Core.AtomTable.Intern(p.Name, permanent: true).Id, p.Arity));
            foreach (var p in dynamicSet)
                own.Add(Shumway.Core.FunctorTable.Intern(
                    Shumway.Core.AtomTable.Intern(p.Name, permanent: true).Id, p.Arity));
            var inner = metaSpec;
            metaSpec = (fid, local) => own.Contains(fid) ? null : inner(fid, local);
        }
        var rewriteCtx = new ModuleRewrite.Context(
            moduleName, localFids, dynamicFids, importFidMap)
        {
            ScopesOperators = isExportQualified,
            MetaArgSpec = metaSpec,
            QualifiedStaticResolver = qualifiedResolver,
            OwnsDynamics = isExportQualified && !arityCompat,
            DefinesIsoNames = arityCompat,
            IsOwnDynamic = dynamicFids.Contains,
            IsVisibleGlobal = isVisibleGlobal,
            SourceOwnsDynamics = sourceOwnsDynamics,
        };
        var rewritten = new List<Clause>(staticClauses.Count);
        foreach (var clause in staticClauses)
            rewritten.Add(ModuleRewrite.Rewrite(clause, rewriteCtx));

        // Release drops the per-clause Meta/DbgInfo markers
        // from the emitted bytecode. Combined with the Source-string
        // strip below, a Release .shmo carries no debug information at
        // all — that's what `-r` promises and IP-protection workflows
        // rely on. Debug keeps the markers so stack-trace mapping
        // continues to work in dev builds.
        // ADR-035 — the Debuggable build mode bakes the debuggable WAM (frames on every
        // rule clause, every named var in a Y slot, no trimming, no cut-elision, runtime-
        // switchable last call, stop sites + var maps) straight into the .shmo, so a debug
        // bundle is debuggable with no re-consult at load. DebugFileId blames the module's
        // own file (by base name, the identity DebugSiteTable uses) for any position that
        // doesn't carry its own — matching the <module>.pl the load path materialises for
        // display. Plain Debug (source-retention only) stays release-shape.
        bool debugBuild = buildMode == ShmoBuildMode.Debuggable;
        // ADR-030: the module alone decides which trailing cuts go, so they go
        // here, as in a consult; the linker takes this code as it is.
        var moduleCompiler = new ModuleCompiler
        {
            EmitDebugInfo = buildMode != ShmoBuildMode.Release,
            DebugCodegen = debugBuild,
            DebugFileId = debugBuild
                ? Shumway.Core.DebugSiteTable.InternFile(moduleName + ".pl")
                : 0,
            ElideRedundantCuts = !debugBuild,
            // A module with module/2 is of the standard's world.
            ArityArithmetic = arityCompat && !isExportQualified,
        };
        var module = moduleCompiler.Compile(rewritten);
        byte[] bytecode = CompiledModuleCodec.Encode(module);

        // ADR-023 priming — compile a static-style WAM snapshot of each
        // `:- dynamic`/`:- visible` predicate's clauses (the same ClausePipeline
        // transform + ModuleRewrite a static predicate gets, then compiled as an
        // ordinary try_me_else chain). This is the from-the-first-call form the
        // engine runs and evicts on the first mutation. In-memory only — not
        // serialized into the .shmo (the runtime rebuilds its own snapshot from
        // the live clauses); it exists so --dump-wam / --dump-il can show the
        // WAM/IL these predicates actually run, which the empty static module
        // (their clauses live in DynamicSeeds) otherwise hides.
        byte[]? dynamicSnapshotBytecode = null;
        if (dynamicClauseAccum.Count > 0)
        {
            var snapInput = new List<Clause>();
            foreach (var kv in dynamicClauseAccum)
                snapInput.AddRange(
                    ClausePipeline.Apply(kv.Value, new Shumway.Compiler.Modes.ModeTable(),
                        cutsReachTheClause: arityCuts));
            var snapRewritten = new List<Clause>(snapInput.Count);
            foreach (var c in snapInput)
                snapRewritten.Add(ModuleRewrite.Rewrite(c, rewriteCtx));
            dynamicSnapshotBytecode =
                CompiledModuleCodec.Encode(moduleCompiler.Compile(snapRewritten));
        }

        // Release also drops the Source string from the
        // .shmo. Combined with the bytecode-side DbgInfo strip above,
        // the Release artifact contains no recoverable Prolog source —
        // and the source-less LoadBundle path means the engine
        // can still dispatch it. Debug keeps Source so the linker's
        // map output, the IL warmup's source-position helpers, and
        // standard "consult from source" tooling stay intact.
        // With keepSource (--with-source) a release build keeps it as well:
        // its bytecode is the release one, and the text rides along.
        string persistedSource = buildMode == ShmoBuildMode.Release && !keepSource ? "" : source;

        // A multifile clause the consult pipeline stored is already rewritten
        // under its module (ConsultPipeline.StoreDynamicClause), so a call in it
        // to this module's local reads Module$name, and to an import
        // Source$name. Its edges name the predicate, as the source's would.
        var rewrittenSpelling = RewrittenSpellings(moduleName, definedOrder, definedSet,
            publicSet, dynamicSet, imports);
        if (rewrittenSpelling.Count > 0)
        {
            foreach (var head in dynamicSet)
                if (callGraph.TryGetValue(head, out var edges))
                    foreach (var (spelled, own) in rewrittenSpelling)
                        if (edges.Remove(spelled)) edges.Add(own);
            foreach (var (spelled, own) in rewrittenSpelling)
            {
                if (metaRefs.Contains(spelled)) metaRefs.Add(own);
                if (directRefs.Contains(spelled)) directRefs.Add(own);
            }
        }

        // stamp each edge with the module-wide
        // DIRECT-vs-META marker (meta-only targets get IsMeta=true).
        var callGraphRO = new Dictionary<PredicateRef, IReadOnlyList<ShmoCallEdge>>();
        foreach (var (k, v) in callGraph)
        {
            var edgeArr = new ShmoCallEdge[v.Count];
            int ei = 0;
            foreach (var t in v)
                edgeArr[ei++] = new ShmoCallEdge(
                    t, metaRefs.Contains(t) && !directRefs.Contains(t));
            callGraphRO[k] = edgeArr;
        }

        var dynamicSeeds = new List<ShmoDynamicSeed>(dynamicSeedAccum.Count);
        foreach (var (ind, encodedList) in dynamicSeedAccum)
        {
            // A multifile seed is pre-mangled here, under its origin module —
            // several modules contribute clauses to the same fid, so the
            // load-time per-fid seed-module rewrite (one module context for
            // all of a fid's clauses) cannot be used. The rewrite is
            // idempotent for the linker's recompile paths: an already-mangled
            // `module$name` never matches a local fid again.
            if (multifileSet?.Contains(ind) == true)
            {
                var raw = dynamicClauseAccum[ind];
                var pre = new List<byte[]>(raw.Count);
                foreach (var c in raw)
                    pre.Add(TermCodec.EncodeClause(ModuleRewrite.Rewrite(c, rewriteCtx)));
                dynamicSeeds.Add(new ShmoDynamicSeed(ind, pre, multifile: true,
                    singleSided: singleSided?.Remove(ind) == true));
            }
            else
                dynamicSeeds.Add(new ShmoDynamicSeed(ind, encodedList,
                    singleSided: singleSided?.Remove(ind) == true));
        }
        // Those with no clause for the store: the mark alone.
        if (singleSided is not null)
            foreach (var ind in singleSided)
                dynamicSeeds.Add(new ShmoDynamicSeed(ind, Array.Empty<byte[]>(), singleSided: true));

        // the LTO channel: persist the raw static clauses
        // (pre-unfold, pre-pipeline) so the linker can re-run the full
        // transform stack (cross-module unfold included) and recompile this
        // module without its source. Release included by design — the .shmo
        // is an intermediate artifact; IP stripping applies to .shum/exe.
        var clauseTerms = new List<byte[]>(staticInput.Count);
        foreach (var clause in staticInput)
            clauseTerms.Add(buildMode == ShmoBuildMode.Release
                ? TermCodec.EncodeClause(clause) : TermCodec.EncodeDebugClause(clause));

        var obj = new ShmoObject(
            moduleName: moduleName,
            source: persistedSource,
            bytecode: bytecode,
            defined: defined,
            ensureLinked: ensureLinked,
            callGraph: callGraphRO,
            qualifiedRefs: qualifiedRefs,
            buildMode: buildMode,
            dynamicSeeds: dynamicSeeds,
            clauseTerms: clauseTerms,
            arityCompat: arityCompat,
            nativeBlocks: blocks,
            nativeFunctions: nativeSet?.ToList(),
            nativeDecls: nativeDecls,
            operators: operatorDefs,
            isExportQualified: isExportQualified,
            exports: exports?.ToList(),
            imports: imports,
            libraryDeps: libraryDeps,
            dialect: dialect,
            flags: flagSettings,
            initializationGoals: initializationGoals,
            dynamicLibraries: dynamicLibraries,
            metaPredicates: metaPredicates)
        {
            KnewItsCallees = knewItsCallees,
            Asserted = asserted,
        };
        obj.DynamicSnapshotBytecode = dynamicSnapshotBytecode;
        return new ShmoCompileResult(obj, errors, warnings);
    }

    /// <summary>Like <see cref="TryCompileSource"/> but reads the
    /// source from <paramref name="path"/> and uses the file's bare
    /// name (sans extension) as the module-name fallback.</summary>
    /// <summary>What an object compiled file-at-a-time would silently lose,
    /// described for an error, or null when nothing is lost.
    ///
    /// <para>A hook is a consult-time concept: the consult pipeline
    /// recognises the head, activates it early and adds it to the engine's
    /// expansion aggregate. Compiled file-at-a-time there is no aggregate to
    /// join, so the clause lands as an ordinary predicate (local, mangled,
    /// and pruned by the linker for good measure) and the hook never fires:
    /// the same source means two things. A module-qualified clause head is
    /// read as the term it is and defines a predicate for ':'/2.</para>
    ///
    /// <para>Read off the object, not the text: a file that merely calls
    /// term_expansion/2, names it in a comment, or declares it
    /// <c>multifile</c> or <c>dynamic</c> with no clause of its own compiles
    /// fine.</para></summary>
    public static string? WhatFileAtATimeLoses(ShmoObject obj)
    {
        foreach (var d in obj.Defined)
        {
            if (d.Indicator is { Name: ":", Arity: 2 })
                return "defines a module-qualified clause head (a ':'/2 predicate).";
            // The name may carry the module prefix of an export-qualified
            // module (Name$p); the hook is what it ends with.
            string name = d.Indicator.Name;
            int cut = name.LastIndexOf('$');
            if (cut >= 0) name = name[(cut + 1)..];
            if (((name == "term_expansion" && d.Indicator.Arity is 2 or 6)
                    || (name == "goal_expansion" && d.Indicator.Arity == 2))
                && HasClauses(obj, d))
                return $"defines {name}/{d.Indicator.Arity}, a load-time expansion hook.";
        }
        return null;
    }

    /// <summary>A static predicate is in <see cref="ShmoObject.Defined"/>
    /// because it has clauses; a dynamic one (multifile included) also for
    /// its declaration alone, its clauses being its seeds.</summary>
    internal static bool HasClauses(ShmoObject obj, ShmoDefinedPredicate d)
    {
        if (d.Visibility != PredicateVisibility.Dynamic) return true;
        foreach (var seed in obj.DynamicSeeds)
            if (seed.Indicator.Equals(d.Indicator)) return seed.EncodedClauses.Count > 0;
        return false;
    }

    /// <summary>Compiles the file at <paramref name="path"/>, read in
    /// <paramref name="sourceEncoding"/> (an engine encoding name; null for
    /// UTF-8) when no byte order mark or leading <c>:- encoding/1</c> says
    /// otherwise, as are the files it includes.</summary>
    public static ShmoCompileResult TryCompileFile(string path,
        ShmoBuildMode buildMode = ShmoBuildMode.Release,
        int maxErrors = 100,
        bool arityCompat = false,
        bool withSource = false,
        IReadOnlyList<string>? libraryDirs = null,
        string? sourceEncoding = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        string source = Shumway.Core.TextFile.ReadAllText(path, sourceEncoding
            ?? (arityCompat ? Shumway.Compiler.Parsing.PrologFlags.ArityTextEncoding : "utf8"));
        string fallback = Path.GetFileNameWithoutExtension(path);
        return TryCompileSource(source, fallback, buildMode, maxErrors, arityCompat,
            includeBaseDir: Path.GetDirectoryName(Path.GetFullPath(path)), withSource: withSource,
            libraryDirs: libraryDirs, sourceFile: Path.GetFullPath(path), sourceEncoding: sourceEncoding);
    }

    // ------------------------------------------------------------------------
    // Directive handling
    // ------------------------------------------------------------------------

    /// <summary>Returns true iff the directive was a <c>:- module/1</c>;
    /// a module directive overwrites <paramref name="moduleName"/> (which
    /// arrives pre-seeded with the per-file fallback).</summary>
    private static bool ProcessDirective(Term body, ref string moduleName,
        HashSet<PredicateRef> publicSet,
        HashSet<PredicateRef> dynamicSet,
        HashSet<PredicateRef> multifileSet,
        List<PredicateRef> ensureLinked,
        HashSet<PredicateRef> tabledSet,
        HashSet<PredicateRef> nativeSet)
    {
        // ADR-024 — `:- native fn/N` marks a native (P/Invoke / managed-snapshot)
        // function. Recorded so a source-stripped bundle restores it at load.
        if (body is CompoundTerm nat && nat.Functor == "native" && nat.Args.Length == 1)
        {
            foreach (var spec in ReadFunctorSpecs(nat.Args[0], "native"))
                nativeSet.Add(spec);
            return false;
        }
        if (body is CompoundTerm m && m.Functor == "module" && m.Args.Length == 1
            && m.Args[0] is AtomTerm a)
        {
            moduleName = a.Name;
            return true;
        }
        if (body is CompoundTerm pub && pub.Functor == "public" && pub.Args.Length == 1)
        {
            foreach (var spec in ReadFunctorSpecs(pub.Args[0], "public"))
                publicSet.Add(spec);
            return false;
        }
        // `dynamic` and its Arity-Prolog spelling `visible` — both declare a
        // mutable predicate. A visible/dynamic predicate with clauses still gets
        // a build-time WAM/IL snapshot (dumped, IL-bakeable) that runs from the
        // first call and is evicted on the first assert/retract (ADR-023).
        if (body is CompoundTerm dyn
            && (dyn.Functor == "dynamic" || dyn.Functor == "visible")
            && dyn.Args.Length == 1)
        {
            // Arity's `:- visible all` and `:- visible arity_builtins` let
            // call/1 reach what it reaches here without them.
            if (IsVisibleOfAll(dyn)) return false;
            foreach (var spec in ReadFunctorSpecs(dyn.Args[0], dyn.Functor))
                dynamicSet.Add(spec);
            return false;
        }
        // `:- multifile foo/N` — several modules contribute clauses to one
        // predicate. Multifile implies dynamic (matching the consult path:
        // MarkDynamic + clause store), so visibility is Dynamic and the
        // linker's globalDynamic namespace — a module list per indicator —
        // merges the contributors with no duplicate_public error. The
        // clauses are pre-mangled under this module at compile time (see
        // CompileFromParts) so the load path needs no per-fid seed module.
        if (body is CompoundTerm mf && mf.Functor == "multifile" && mf.Args.Length == 1)
        {
            foreach (var spec in ReadFunctorSpecs(mf.Args[0], "multifile"))
            {
                multifileSet.Add(spec);
                dynamicSet.Add(spec);
            }
            return false;
        }
        // :- ensure_linked(Indicator) — GNU-Prolog-style hint that the
        // named predicate is reachable even though the static call
        // graph doesn't show it (typically because it's the target of a
        // runtime meta-call). The linker treats every
        // ensure_linked indicator as an additional reachability root,
        // so the predicate's defining module survives dead-code
        // elimination and its own callees get walked.
        if (body is CompoundTerm el && el.Functor == "ensure_linked" && el.Args.Length == 1)
        {
            foreach (var spec in ReadFunctorSpecs(el.Args[0], "ensure_linked"))
                ensureLinked.Add(spec);
            return false;
        }
        // ADR-077: `:- table p/N`. CompileFromParts applies the transform, so
        // the object's code is the tabled form and a bundle with no source
        // tables too.
        if (body is CompoundTerm tbl && tbl.Functor == "table" && tbl.Args.Length == 1)
        {
            foreach (var spec in ReadFunctorSpecs(tbl.Args[0], "table"))
                tabledSet.Add(spec);
            return false;
        }
        // Other directives (op/3, set_prolog_flag, etc.) are ignored
        // by the shmo writer — they don't affect link-time semantics.
        return false;
    }

    /// <summary>Arity's <c>:- arith(long)</c> and <c>:- arith(short)</c>
    /// compile a file with integer arithmetic, where <c>/</c> of two integers
    /// is an integer. Every result of the file would be another here, so the
    /// directive is refused and not passed over. Null for any other one.</summary>
    internal static string? RefusedArithmeticOption(Term directive)
        => directive is CompoundTerm { Functor: "arith", Args: [AtomTerm { Name: "long" or "short" } option] }
            ? $"':- arith({option.Name})' is not supported: under it '/' of two integers gives an integer, "
                + "and this program would compute other numbers. Take the directive out and write '//' "
                + "where the program needs an integer."
            : null;

    internal static bool IsVisibleOfAll(Term directive)
        => directive is CompoundTerm { Functor: "visible", Args: [AtomTerm { Name: "all" or "arity_builtins" }] };

    private static IEnumerable<PredicateRef> ReadFunctorSpecs(Term arg, string directive)
    {
        var collected = new List<PredicateRef>();
        if (TryReadSpecForms(arg, collected)) return collected;
        throw new InvalidOperationException(
            $"Malformed :- {directive} directive (expected Name/Arity, a list of them, "
            + "or a comma-separated sequence).");
    }

    // ADR-038 — walk a module's export list, yielding each Name/Arity and
    // skipping the rest (an op/3 spec). An import list is read strictly, by
    // ConsultPipeline.ReadImportList.
    private static IEnumerable<PredicateRef> ReadPiListLenient(Term list)
    {
        Term cursor = list;
        while (cursor is CompoundTerm { Functor: ".", Args: [var head, var tail] })
        {
            if (head is CompoundTerm { Functor: "/", Args: [AtomTerm n, IntTerm a] })
                yield return new PredicateRef(n.Name, (int)a.Value);
            cursor = tail;
        }
    }

    // ADR-038 — recognise a use_module spec: library(X) (baked = a built-in C#
    // constraint library) or a bare atom naming a file.
    private static bool TryReadLibrarySpec(Term spec, out string libName, out bool baked)
    {
        if (spec is CompoundTerm { Functor: "library", Args: [AtomTerm lib] })
        {
            libName = lib.Name;
            baked = LibraryBundles.IsEngineLibrary(lib.Name);
            return true;
        }
        if (spec is AtomTerm fileAtom)
        {
            libName = fileAtom.Name;
            baked = false;
            return true;
        }
        libName = "";
        baked = false;
        return false;
    }

    /// <summary>Accepts a single <c>Name/Arity</c>, a Prolog list of
    /// them, or a comma-conjunction (<c>a/0, b/1, c/2</c>) — GNU
    /// Prolog's grouped <c>:- dynamic</c> / <c>:- public</c> form.
    /// Returns <c>false</c> if any leaf doesn't parse as a functor
    /// spec.</summary>
    private static bool TryReadSpecForms(Term term, List<PredicateRef> output)
    {
        if (TryReadFunctorSpec(term, out var single))
        {
            output.Add(single);
            return true;
        }
        // Comma-conjunction: walk both sides.
        if (term is CompoundTerm conj && conj.Functor == "," && conj.Args.Length == 2)
        {
            return TryReadSpecForms(conj.Args[0], output)
                && TryReadSpecForms(conj.Args[1], output);
        }
        // Prolog list: walk cons cells.
        Term cursor = term;
        int start = output.Count;
        while (cursor is CompoundTerm cons && cons.Functor == "." && cons.Args.Length == 2)
        {
            if (!TryReadFunctorSpec(cons.Args[0], out var spec))
            {
                output.RemoveRange(start, output.Count - start);
                return false;
            }
            output.Add(spec);
            cursor = cons.Args[1];
        }
        if (cursor is AtomTerm { Name: "[]" }) return true;
        output.RemoveRange(start, output.Count - start);
        return false;
    }

    /// <summary>arity_compat: <c>:- extrn p/N:interp</c> names a predicate
    /// whose clauses exist only at run time, asserted or consulted, which is
    /// a dynamic one. Returns the <c>dynamic</c> directive for the indicators
    /// so annotated, or null when the directive has none.</summary>
    internal static Term? InterpExtrnAsDynamic(Term directive)
    {
        if (directive is not CompoundTerm { Functor: "extrn", Args.Length: 1 } extrn) return null;
        var specs = new List<Term>();
        var pending = new Stack<Term>();
        pending.Push(extrn.Args[0]);
        while (pending.Count > 0)
        {
            Term t = pending.Pop();
            if (t is CompoundTerm { Functor: "," or ".", Args.Length: 2 } pair)
            {
                pending.Push(pair.Args[1]);
                pending.Push(pair.Args[0]);
            }
            // `:` is looser than `/` in the standard table; a table that puts
            // it below groups the annotation with the arity.
            else if (t is CompoundTerm { Functor: ":", Args: [CompoundTerm { Functor: "/", Args: [AtomTerm, IntTerm] } indicator, AtomTerm { Name: "interp" }] })
                specs.Add(indicator);
            else if (t is CompoundTerm { Functor: "/", Args: [AtomTerm name, CompoundTerm { Functor: ":", Args: [IntTerm arity, AtomTerm { Name: "interp" }] }] })
                specs.Add(new CompoundTerm("/", new Term[] { name, arity }));
            // `(p/1, q/2):interp`: the annotation is of each of them.
            else if (t is CompoundTerm { Functor: ":", Args: [CompoundTerm { Functor: "," or "." } several, AtomTerm { Name: "interp" }] })
            {
                var inside = new Stack<Term>();
                inside.Push(several);
                var found = new List<Term>();
                while (inside.Count > 0)
                {
                    Term one = inside.Pop();
                    if (one is CompoundTerm { Functor: "," or ".", Args.Length: 2 } more)
                    {
                        inside.Push(more.Args[1]);
                        inside.Push(more.Args[0]);
                    }
                    else if (one is CompoundTerm { Functor: "/", Args: [AtomTerm, IntTerm] }) found.Add(one);
                }
                specs.AddRange(found);
            }
        }
        if (specs.Count == 0) return null;
        Term list = new AtomTerm("[]");
        for (int i = specs.Count - 1; i >= 0; i--)
            list = new CompoundTerm(".", new Term[] { specs[i], list });
        return new CompoundTerm("dynamic", new Term[] { list });
    }

    private static bool TryReadFunctorSpec(Term term, out PredicateRef spec)
    {
        // arity_compat — strip an Arity directive annotation (`foo/8:far`,
        // `f/2:system(...)`); see PrologEngine's twin. `:` is looser than `/`
        // (600 vs 400, as in GNU/SWI/Scryer), so the annotation wraps the whole
        // indicator; the tighter grouping is accepted too, for sources read
        // under a table that puts `:` below `/`.
        if (term is CompoundTerm { Functor: ":", Args.Length: 2 } outerColon)
            term = outerColon.Args[0];
        if (term is CompoundTerm slash && slash.Functor == "/" && slash.Args.Length == 2
            && slash.Args[0] is AtomTerm name)
        {
            Term arityTerm = slash.Args[1];
            if (arityTerm is CompoundTerm colon && colon.Functor == ":"
                && colon.Args.Length == 2)
                arityTerm = colon.Args[0];
            if (arityTerm is IntTerm arity)
            {
                spec = new PredicateRef(name.Name, (int)arity.Value);
                return true;
            }
        }
        spec = default;
        return false;
    }

    // ------------------------------------------------------------------------
    // Clause head extraction
    // ------------------------------------------------------------------------

    // Built on first use: compiling the prelude is not free, and only a
    // condition that names neither a builtin nor this file's predicate asks.
    internal static readonly Lazy<HashSet<PredicateRef>> PreludePublics = new(() =>
    {
        var publics = new HashSet<PredicateRef>();
        foreach (var d in ShmoLinker.PreludeObject.Defined)
            if (d.Visibility == PredicateVisibility.Public) publics.Add(d.Indicator);
        return publics;
    });

    /// <summary>ADR-059 (Arity amendment): a public, dynamic or
    /// multifile declaration is refused where a consult refuses a clause for
    /// the name, by the kinds a toolchain knows, and so are the clauses of
    /// what no module defines. The object's other predicates are its
    /// module's own, as a named module's are in a consult. One report per
    /// name.</summary>
    private static List<Clause> DropRefusedDefinitions(List<Clause> clauses, HashSet<PredicateRef> publicSet,
        HashSet<PredicateRef> dynamicSet, HashSet<PredicateRef>? multifileSet, bool arityCompat,
        bool isModule, string? dialect, ref List<ShmoCompileError>? warnings)
    {
        var context = isModule ? ConsultPipeline.HeadContext.Module
            : dialect is not null ? ConsultPipeline.HeadContext.GlobalLibrary
            : ConsultPipeline.HeadContext.GlobalProgram;
        List<PredicateRef>? refused = null;
        List<ShmoCompileError>? reports = warnings;
        void Refuse(PredicateRef r, bool silent)
        {
            if (refused?.Contains(r) == true) return;
            (refused ??= new List<PredicateRef>()).Add(r);
            if (!silent)
                (reports ??= new List<ShmoCompileError>()).Add(new ShmoCompileError(arityCompat
                    ? $"redefinition of builtin {r.Name}/{r.Arity} ignored (arity_compat)"
                    : $"no permission to modify static procedure ({r.Name})/{r.Arity}: ignored", 0, 0));
        }
        void Declared(PredicateRef r)
        {
            if (arityCompat && ReftypeInterface.RefusesDeclaration(r.Name, r.Arity))
            {
                Refuse(r, silent: ReftypeInterface.IsInterfacePredicate(r.Name, r.Arity));
                return;
            }
            if (PrologEngine.StaticSystemKindOf(r.Name, r.Arity) is not { } kind) return;
            int fid = Shumway.Core.FunctorTable.Intern(Shumway.Core.AtomTable.Intern(r.Name, permanent: true).Id, r.Arity);
            var rule = ConsultPipeline.RuleOf(kind, PrologEngine.IsEngineControlFunctor(fid), context,
                arityCompat, dialect is not null,
                userMayDefine: PrologEngine.IsGlobalHookFunctor(fid) || Prelude.DynamicDeclarations.Contains(r));
            if (rule is ConsultPipeline.HeadRule.Refuse or ConsultPipeline.HeadRule.Drop)
                Refuse(r, silent: rule == ConsultPipeline.HeadRule.Drop);
        }
        foreach (var r in publicSet) Declared(r);
        foreach (var r in dynamicSet) Declared(r);
        if (multifileSet is not null) foreach (var r in multifileSet) Declared(r);
        List<Clause>? kept = null;
        for (int i = 0; i < clauses.Count; i++)
        {
            bool drop = false;
            if (clauses[i].Kind != ClauseKind.Directive && TryExtractHead(clauses[i]) is { } h
                && PrologEngine.StaticSystemKindOf(h.Name, h.Arity) is { } kind)
            {
                int fid = Shumway.Core.FunctorTable.Intern(Shumway.Core.AtomTable.Intern(h.Name, permanent: true).Id, h.Arity);
                if (ConsultPipeline.NoModuleDefines(kind, PrologEngine.IsEngineControlFunctor(fid),
                        arityProgram: arityCompat && !isModule))
                {
                    drop = true;
                    Refuse(h, silent: dialect is not null);
                }
            }
            if (drop) kept ??= clauses.GetRange(0, i);
            else kept?.Add(clauses[i]);
        }
        warnings = reports;
        if (refused is null) return clauses;
        foreach (var r in refused)
        {
            publicSet.Remove(r);
            dynamicSet.Remove(r);
            multifileSet?.Remove(r);
        }
        return kept ?? clauses;
    }

    private static PredicateRef? TryExtractHead(Clause c)
    {
        Term headTerm = c.Kind == ClauseKind.Rule
            && c.Term is CompoundTerm rule
            && rule.Functor == ":-" && rule.Args.Length == 2
                ? rule.Args[0]
                : c.Term;

        return headTerm switch
        {
            AtomTerm at => new PredicateRef(at.Name, 0),
            CompoundTerm ct => new PredicateRef(ct.Functor, ct.Args.Length),
            _ => null,
        };
    }

    private static Term ExtractBody(Clause c)
    {
        if (c.Kind == ClauseKind.Rule
            && c.Term is CompoundTerm rule
            && rule.Functor == ":-" && rule.Args.Length == 2)
        {
            return rule.Args[1];
        }
        return new AtomTerm("true");
    }

    // ------------------------------------------------------------------------
    // Body walking — extract every call site
    // ------------------------------------------------------------------------

    /// <summary>The spelling <see cref="ModuleRewrite"/> gives a call to each
    /// local of <paramref name="moduleName"/> it renames (neither public nor
    /// dynamic), <c>Module$name</c>, and to each import, <c>Source$name</c>,
    /// mapped to the name the source calls. A spelling that is itself defined
    /// here names itself and is left out.</summary>
    private static Dictionary<PredicateRef, PredicateRef> RewrittenSpellings(
        string moduleName, List<PredicateRef> defined, HashSet<PredicateRef> definedSet,
        HashSet<PredicateRef> publicSet, HashSet<PredicateRef> dynamicSet,
        IReadOnlyList<ShmoImportEntry>? imports)
    {
        var map = new Dictionary<PredicateRef, PredicateRef>();
        if (imports is not null)
            foreach (var imp in imports)
                map[new PredicateRef(imp.Source + "$" + imp.Pred.Name, imp.Pred.Arity)] = imp.Pred;
        foreach (var p in defined)
            if (!publicSet.Contains(p) && !dynamicSet.Contains(p))
                map[new PredicateRef(moduleName + "$" + p.Name, p.Arity)] = p;
        foreach (var p in definedSet) map.Remove(p);
        return map;
    }

    private static void CollectCalls(Term body,
        HashSet<PredicateRef> edges,
        List<QualifiedPredicateRef> qualifiedRefs)
    {
        switch (body)
        {
            case CompoundTerm c:
                // Conjunction / disjunction / if-then / soft cut / not-provable
                // — control structures, descend into args but emit nothing.
                if ((c.Functor == "," || c.Functor == ";" || c.Functor == "->"
                     || c.Functor == "*->" ) && c.Args.Length == 2)
                {
                    CollectCalls(c.Args[0], edges, qualifiedRefs);
                    CollectCalls(c.Args[1], edges, qualifiedRefs);
                    return;
                }
                if ((c.Functor == "\\+" || c.Functor == "not") && c.Args.Length == 1)
                {
                    CollectCalls(c.Args[0], edges, qualifiedRefs);
                    return;
                }
                // Module-qualified goal: Module:Goal. Emit a qualified
                // ref (resolved against that module's public set by the
                // linker) and don't add the goal to the unqualified
                // edges — it's not a free reference.
                if (c.Functor == ":" && c.Args.Length == 2
                    && c.Args[0] is AtomTerm modAtom)
                {
                    AddQualifiedCallTarget(modAtom.Name, c.Args[1], qualifiedRefs);
                    return;
                }
                // call/1 with a statically known goal: descend.
                if (c.Functor == "call" && c.Args.Length == 1)
                {
                    CollectCalls(c.Args[0], edges, qualifiedRefs);
                    return;
                }
                // '$call'(Goal, Whole, V1..Vk) names the helper it calls when
                // Goal does not convert, with Goal as its last argument.
                if (c.Functor == "$call" && c.Args.Length >= 3 && c.Args[1] is AtomTerm wholeC)
                {
                    edges.Add(new PredicateRef("$call", c.Args.Length));
                    edges.Add(new PredicateRef(wholeC.Name, c.Args.Length - 1));
                    return;
                }
                // call/N closure, as a raw (dynamic) body still has it: the
                // target is the closure with the extra arguments, as in
                // MarkCalls. A transformed body has it rewritten already.
                if (c.Functor == "call" && c.Args.Length >= 2)
                {
                    edges.Add(new PredicateRef("call", c.Args.Length));
                    int extra = c.Args.Length - 1;
                    if (c.Args[0] is AtomTerm closA
                        && !IsControlConstructName(closA.Name, extra))
                        edges.Add(new PredicateRef(closA.Name, extra));
                    else if (c.Args[0] is CompoundTerm closC && closC.Functor != ":"
                        && !IsControlConstructName(closC.Functor, closC.Args.Length + extra))
                        edges.Add(new PredicateRef(closC.Functor, closC.Args.Length + extra));
                    return;
                }
                // Meta-builtins that take a Goal argument and run it.
                // Without descending into the goal, the call graph
                // misses every predicate that appears only inside
                // catch / findall / bagof / setof / forall / once /
                // ignore / not — and the linker drops them, so the
                // bundle can't dispatch them at runtime. The outer
                // builtin itself stays as a regular edge (it's a
                // registered builtin so the linker resolves it).
                if (c.Functor == "catch" && c.Args.Length == 3)
                {
                    edges.Add(new PredicateRef("catch", 3));
                    CollectCalls(c.Args[0], edges, qualifiedRefs);
                    CollectCalls(c.Args[2], edges, qualifiedRefs);
                    return;
                }
                if ((c.Functor == "findall" && c.Args.Length == 3)
                    || (c.Functor == "aggregate_all" && c.Args.Length == 3))
                {
                    edges.Add(new PredicateRef(c.Functor, 3));
                    CollectCalls(c.Args[1], edges, qualifiedRefs);
                    return;
                }
                // The V^ prefixes of a raw bagof/setof goal bind, they are
                // not called.
                if ((c.Functor == "bagof" || c.Functor == "setof") && c.Args.Length == 3)
                {
                    edges.Add(new PredicateRef(c.Functor, 3));
                    Term goal = c.Args[1];
                    while (goal is CompoundTerm { Functor: "^", Args.Length: 2 } caret)
                        goal = caret.Args[1];
                    CollectCalls(goal, edges, qualifiedRefs);
                    return;
                }
                if (c.Functor == "findall" && c.Args.Length == 4)
                {
                    edges.Add(new PredicateRef("findall", 4));
                    CollectCalls(c.Args[1], edges, qualifiedRefs);
                    return;
                }
                if (c.Functor == "forall" && c.Args.Length == 2)
                {
                    edges.Add(new PredicateRef("forall", 2));
                    CollectCalls(c.Args[0], edges, qualifiedRefs);
                    CollectCalls(c.Args[1], edges, qualifiedRefs);
                    return;
                }
                if ((c.Functor == "once" || c.Functor == "ignore")
                    && c.Args.Length == 1)
                {
                    edges.Add(new PredicateRef(c.Functor, 1));
                    CollectCalls(c.Args[0], edges, qualifiedRefs);
                    return;
                }
                // A predicate the prelude declares with meta_predicate runs
                // its goal arguments: ifthenelse/3, setup_call_cleanup/3.
                if (PreludeGoalArguments(c) is { } goalArgs)
                    for (int i = 0; i < goalArgs.Length; i++)
                        if (goalArgs[i] == 0) CollectCalls(c.Args[i], edges, qualifiedRefs);
                // Anything else is a direct call site — emit name/arity.
                edges.Add(new PredicateRef(c.Functor, c.Args.Length));
                return;

            case AtomTerm a:
                // Cut is structural — not a call.
                if (a.Name == "!") return;
                // Atom as goal — name/0.
                edges.Add(new PredicateRef(a.Name, 0));
                return;

            // Numbers / strings / vars as goals are call/1 fodder — at
            // shmo time we have no way to resolve them; the user must
            // declare :- ensure_linked/1 for any predicate reachable
            // only via runtime meta-call.
            default:
                return;
        }
    }

    // ------------------------------------------------------------------------
    // DIRECT-vs-META reference marking
    // ------------------------------------------------------------------------

    /// <summary>Walks a PRE-MetaTransform body recording every unqualified
    /// reference into <paramref name="directRefs"/> (plain body goal) or
    /// <paramref name="metaRefs"/> (inside a meta-call argument). The meta
    /// positions: <c>call/1</c>'s goal (recursively), a <c>call/N</c>
    /// closure's effective target (<c>call(g, X)</c> → <c>g/1</c>), and the
    /// goal arguments of <c>catch/3</c> (goal + recovery),
    /// <c>findall/3,4</c>, <c>bagof/3</c>, <c>setof/3</c>, <c>forall/2</c>
    /// and <c>ignore/1</c>: the constructs that take a goal as a term. Control
    /// constructs (<c>,</c> <c>;</c> <c>-&gt;</c> <c>*-&gt;</c>, <c>\+/1</c>,
    /// <c>not/1</c>, <c>once/1</c>, <c>ifthen/2</c>, <c>ifthenelse/3</c>)
    /// propagate the current context; a <c>^/2</c> existential wrapper inside a meta goal is
    /// transparent. Module-qualified goals are skipped (the qualified-ref
    /// channel resolves those). The walk mirrors <see cref="CollectCalls"/>'
    /// target shapes so the recorded indicators line up with the edges the
    /// transformed-body walk emits.</summary>
    // Every assert written with its clause in place, wherever it stands in
    // the body: under a control construct, or in the goal a meta-call takes.
    private static void CollectAsserted(Term body, HashSet<PredicateRef> into)
    {
        var pending = new Stack<Term>();
        pending.Push(body);
        while (pending.Count > 0)
        {
            if (pending.Pop() is not CompoundTerm c) continue;
            bool adds = (c.Functor is "assert" or "asserta" or "assertz" && c.Args.Length == 1)
                || (c.Functor == "assert" && c.Args.Length == 2);
            if (!adds)
            {
                foreach (var arg in c.Args) pending.Push(arg);
                continue;
            }
            Term head = c.Args[0] is CompoundTerm { Functor: ":-", Args.Length: 2 } rule ? rule.Args[0] : c.Args[0];
            if (head is AtomTerm atom) into.Add(new PredicateRef(atom.Name, 0));
            else if (head is CompoundTerm { Functor: not ":" } compound)
                into.Add(new PredicateRef(compound.Functor, compound.Args.Length));
        }
    }

    // The meta-argument spec of a goal the prelude declares with
    // meta_predicate: 0 marks an argument that is run as a goal.
    private static int[]? PreludeGoalArguments(CompoundTerm goal)
        => ModuleRewrite.DefaultMetaArgSpec(
            Shumway.Core.FunctorTable.Intern(
                Shumway.Core.AtomTable.Intern(goal.Functor, permanent: true).Id, goal.Args.Length),
            localModule: null);

    private static void MarkCalls(Term body, bool inMeta,
        HashSet<PredicateRef> metaRefs, HashSet<PredicateRef> directRefs)
    {
        switch (body)
        {
            case CompoundTerm c:
                if ((c.Functor == "," || c.Functor == ";" || c.Functor == "->"
                     || c.Functor == "*->") && c.Args.Length == 2)
                {
                    MarkCalls(c.Args[0], inMeta, metaRefs, directRefs);
                    MarkCalls(c.Args[1], inMeta, metaRefs, directRefs);
                    return;
                }
                // The control forms of a compiled program: a goal written in
                // one is a call of the clause, as one written beside it. The
                // linker wants its predicate defined somewhere, as the
                // dialect's own does. A snip is read as once/1.
                if ((c.Functor is "\\+" or "not" or "once" && c.Args.Length == 1)
                    || (c.Functor == "ifthen" && c.Args.Length == 2)
                    || (c.Functor == "ifthenelse" && c.Args.Length == 3))
                {
                    foreach (Term arg in c.Args) MarkCalls(arg, inMeta, metaRefs, directRefs);
                    return;
                }
                if (c.Functor == ":" && c.Args.Length == 2
                    && c.Args[0] is AtomTerm)
                    return;   // qualified ref — separate resolution channel.
                if (c.Functor == "call" && c.Args.Length == 1)
                {
                    MarkCalls(c.Args[0], inMeta: true, metaRefs, directRefs);
                    return;
                }
                if (c.Functor == "$call" && c.Args.Length >= 3 && c.Args[1] is AtomTerm wholeM)
                {
                    metaRefs.Add(new PredicateRef(wholeM.Name, c.Args.Length - 1));
                    return;
                }
                // call/N closure: the effective runtime target is the
                // closure's functor with the extra args appended —
                // exactly what the static rewrite turns it
                // into, so the recorded indicator matches that edge.
                // Control-construct closures (call((a,b), X) etc.) stay
                // on the runtime CallBuiltin path and produce no edge;
                // skip them here too.
                if (c.Functor == "call" && c.Args.Length >= 2)
                {
                    int extra = c.Args.Length - 1;
                    if (c.Args[0] is AtomTerm closA
                        && !IsControlConstructName(closA.Name, extra))
                        metaRefs.Add(new PredicateRef(closA.Name, extra));
                    else if (c.Args[0] is CompoundTerm closC
                        && !IsControlConstructName(closC.Functor, closC.Args.Length + extra))
                        metaRefs.Add(new PredicateRef(closC.Functor, closC.Args.Length + extra));
                    return;
                }
                if (c.Functor == "catch" && c.Args.Length == 3)
                {
                    MarkCalls(c.Args[0], inMeta: true, metaRefs, directRefs);
                    MarkCalls(c.Args[2], inMeta: true, metaRefs, directRefs);
                    return;
                }
                if ((c.Functor == "findall" || c.Functor == "bagof"
                     || c.Functor == "setof" || c.Functor == "aggregate_all")
                    && c.Args.Length == 3)
                {
                    MarkCalls(c.Args[1], inMeta: true, metaRefs, directRefs);
                    return;
                }
                if (c.Functor == "findall" && c.Args.Length == 4)
                {
                    MarkCalls(c.Args[1], inMeta: true, metaRefs, directRefs);
                    return;
                }
                if (c.Functor == "forall" && c.Args.Length == 2)
                {
                    MarkCalls(c.Args[0], inMeta: true, metaRefs, directRefs);
                    MarkCalls(c.Args[1], inMeta: true, metaRefs, directRefs);
                    return;
                }
                if (c.Functor == "ignore" && c.Args.Length == 1)
                {
                    MarkCalls(c.Args[0], inMeta: true, metaRefs, directRefs);
                    return;
                }
                // Existential quantifier inside a bagof/setof goal —
                // transparent wrapper around the real goal.
                if (c.Functor == "^" && c.Args.Length == 2 && inMeta)
                {
                    MarkCalls(c.Args[1], inMeta: true, metaRefs, directRefs);
                    return;
                }
                if (PreludeGoalArguments(c) is { } metaArgs)
                    for (int i = 0; i < metaArgs.Length; i++)
                        if (metaArgs[i] == 0) MarkCalls(c.Args[i], inMeta: true, metaRefs, directRefs);
                (inMeta ? metaRefs : directRefs)
                    .Add(new PredicateRef(c.Functor, c.Args.Length));
                return;

            case AtomTerm a:
                if (a.Name == "!") return;
                (inMeta ? metaRefs : directRefs)
                    .Add(new PredicateRef(a.Name, 0));
                return;

            default:
                return;
        }
    }

    /// <summary>The control constructs the static
    /// <c>call/N</c> rewrite refuses to extend (they stay on the runtime
    /// dispatcher and never produce a call-graph edge). Mirrors
    /// <c>MetaTransform.IsStaticallyExtendable</c>'s exclude set.</summary>
    private static bool IsControlConstructName(string name, int effectiveArity)
        => (name, effectiveArity) switch
        {
            (",", 2) or (";", 2) or ("->", 2) or ("*->", 2) => true,
            ("\\+", 1) or ("not", 1) => true,
            ("!", 0) => true,
            ("catch", 3) or ("throw", 1) => true,
            ("call", _) => true,
            _ => false,
        };

    private static void AddQualifiedCallTarget(string module, Term goal,
        List<QualifiedPredicateRef> qrefs)
    {
        switch (goal)
        {
            case AtomTerm a:
                if (a.Name != "!")
                    qrefs.Add(new QualifiedPredicateRef(module, a.Name, 0));
                return;
            case CompoundTerm c:
                qrefs.Add(new QualifiedPredicateRef(module, c.Functor, c.Args.Length));
                return;
        }
    }
}
