namespace Shumway.Embedding;

/// <summary>Visibility of a predicate defined in a <c>.shmo</c>.
/// <list type="bullet">
/// <item><c>Local</c> — default. The predicate is not exported to the
/// global namespace; only call sites inside the same module can hit it
/// after a link (if the linker discovers no public/dynamic match
/// elsewhere, a call to a local predicate from another module's bytecode
/// fails with <c>existence_error</c> at runtime, exactly as ISO
/// requires).</item>
/// <item><c>Public</c> — declared <c>:- public foo/N</c>. Contributes to
/// the linker's global namespace and may collide with another module's
/// public of the same indicator (a link-time error).</item>
/// <item><c>Dynamic</c> — declared <c>:- dynamic foo/N</c>. Also
/// contributes to the global namespace; satisfies references even with
/// zero clauses (the linker won't flag the indicator as missing).</item>
/// </list></summary>
public enum PredicateVisibility : byte
{
    Local = 0,
    Public = 1,
    Dynamic = 2,
}

/// <summary>An unqualified predicate indicator <c>Name/Arity</c>. The
/// canonical key in the flat global namespace.</summary>
public readonly record struct PredicateRef(string Name, int Arity)
{
    public override string ToString() => $"{Name}/{Arity}";
}

/// <summary>A module-qualified predicate reference, e.g. <c>lists:append/3</c>.
/// Used only for the rare call site that writes <c>Module:Goal</c> explicitly;
/// the common case is an unqualified <see cref="PredicateRef"/> that the linker
/// resolves against the global namespace.</summary>
public readonly record struct QualifiedPredicateRef(string Module, string Name, int Arity)
{
    public override string ToString() => $"{Module}:{Name}/{Arity}";
}

/// <summary>one call-graph edge: the unqualified target plus
/// the DIRECT-vs-META marker.
///
/// <para><see cref="IsMeta"/> is <c>true</c> when every reference this
/// module makes to <see cref="Target"/> sits inside a meta-call argument
/// — <c>call/1</c>, the <c>call/N</c> closure goal, or the goal argument
/// of <c>findall</c> / <c>bagof</c> / <c>setof</c> / <c>forall</c> /
/// <c>once</c> / <c>ignore</c> / <c>catch</c> / <c>\+</c> / <c>not</c> —
/// and <c>false</c> when at least one reference is a plain body goal
/// (or the target only appears in synthesised helper bodies the
/// transform pipeline produced). The bit is computed module-wide per
/// target (not per call site): the MetaTransform pipeline erases the
/// meta wrappers before the call-graph walk (rewrites
/// <c>call(g(X))</c> to a direct <c>g(X)</c>; findall goals are inlined
/// into <c>$shum_disj</c> helper bodies), so a per-site bit measured on the
/// transformed bodies would mis-mark exactly the sites that matter. A
/// module-wide bit is also the conservative direction — one direct
/// reference anywhere in the module marks every edge to that target
/// direct.</para>
///
/// <para>The linker uses the marker for Arity call semantics (an
/// undeclared predicate that is only ever meta-called links as an
/// implicit empty dynamic); for non-Arity modules it is carried but
/// ignored.</para></summary>
public readonly record struct ShmoCallEdge(PredicateRef Target, bool IsMeta)
{
    public override string ToString() => IsMeta ? $"{Target}[meta]" : Target.ToString();
}

/// <summary>One <c>:- op/3</c> definition a module's source executed at
/// compile time. Carried through
/// <c>.shmo</c> → <c>.shum</c> so <c>LoadBundle</c> can replay it into the
/// runtime engine's operator table — a source-stripped bundle otherwise
/// loses the ops, and any runtime <c>read/1</c> / <c>string_term/2</c> of
/// text using them mis-parses (the debug path never noticed: it re-consults
/// the source, re-executing the directives). <see cref="Type"/> is the
/// canonical specifier atom (<c>fx … yfx</c>).</summary>
public readonly record struct ShmoOperatorDef(int Priority, string Type, string Name)
{
    public override string ToString() => $"op({Priority}, {Type}, {Name})";
}

/// <summary>One <c>set_prolog_flag(Flag, Value)</c> of a module's load, in
/// the order the load made them: compiled from the file alone, its
/// directives; compiled through the consult (<c>--consult</c>), every call
/// that succeeded while the module loaded, an <c>initialization</c> goal's
/// among them. <see cref="Value"/> is the value as <c>writeq</c> writes it.
/// Carried through <c>.shmo</c> to <c>.shum</c>; <c>LoadBundle</c> makes the
/// calls again as the runtime builtin does, so a flag such as
/// <c>lenient_escapes</c> or <c>double_quotes</c> governs what the program
/// reads at run time.</summary>
public readonly record struct ShmoFlagSetting(string Flag, string Value)
{
    public override string ToString() => $"set_prolog_flag({Flag}, {Value})";
}

/// <summary>ADR-038 — one entry of an export-qualified module's import table
/// carried in the <c>.shmo</c>: the bare indicator this module imported, and the
/// name of the export-qualified module that provides it (so a call to
/// <see cref="Pred"/> resolves to <c>Source$Pred</c>). Resolved by
/// <c>shumway-compile</c> at compile time from the imported module's interface.</summary>
public readonly record struct ShmoImportEntry(PredicateRef Pred, string Source)
{
    public override string ToString() => $"{Pred} <- {Source}";
}

/// <summary>ADR-038 — one <c>:- use_module(library(Name))</c> / <c>…, [Imports]</c>
/// dependency recorded in a <c>.shmo</c>. The linker resolves <see cref="LibName"/>
/// like a C linker resolves a symbol (explicit <c>.shmo</c> → passed <c>.shum</c>
/// archive member → library search-path source). <see cref="Filter"/> is the
/// selected indicators for the two-arg form, or <c>null</c> to import the whole
/// export surface. <see cref="Baked"/> marks a built-in C# library
/// (<c>clpfd</c>/…): not a file, replayed as a directive on load.</summary>
public readonly record struct ShmoLibraryDep(
    string LibName, IReadOnlyList<PredicateRef>? Filter, bool Baked)
{
    public override string ToString() => LibName + (Baked ? " [baked]" : "");
}

/// <summary>One predicate defined inside a <c>.shmo</c>, together with
/// its visibility.</summary>
public sealed class ShmoDefinedPredicate
{
    public PredicateRef Indicator { get; }
    public PredicateVisibility Visibility { get; }
    public ShmoDefinedPredicate(PredicateRef indicator, PredicateVisibility visibility)
    {
        Indicator = indicator;
        Visibility = visibility;
    }
}

/// <summary>
/// In-memory representation of a Shumway compiled-object file
/// (<c>.shmo</c>). Built by <c>shumway-compile</c>, consumed by
/// <c>shumway-link</c>.
///
/// <para>The object carries everything the linker needs to resolve and
/// reach-walk a multi-module program:</para>
/// <list type="bullet">
/// <item><see cref="ModuleName"/> — identifier for diagnostics.</item>
/// <item><see cref="Source"/> — original Prolog source. Optional (may be
/// empty for stripped objects); the linker emits source-carrying bundles
/// when present so the runtime <see cref="PrologEngine.LoadBundle(Bundle)"/>
/// path keeps working as it does today.</item>
/// <item><see cref="Bytecode"/> — the per-module
/// <see cref="CompiledModuleCodec"/> output, identical in encoding to
/// what an in-process <c>ConsultString</c> would have produced.</item>
/// <item><see cref="Defined"/> — every predicate this module defines,
/// tagged with its visibility.</item>
/// <item><see cref="EnsureLinked"/> — predicates declared
/// <c>:- ensure_linked/1</c>; the linker treats them as additional
/// reachability roots so a predicate only invoked via runtime meta-call
/// is not dead-code-eliminated.</item>
/// <item><see cref="CallGraph"/> — for each defined predicate, the set
/// of unqualified call targets the linker should follow, each marked
/// direct or meta (<see cref="ShmoCallEdge"/>).</item>
/// <item><see cref="QualifiedRefs"/> — explicit <c>Module:Goal</c> call
/// sites. Rare; resolved against the named module's public set rather
/// than the flat global namespace.</item>
/// </list>
/// </summary>
public sealed class ShmoObject
{
    public string ModuleName { get; }
    public string Source { get; }
    public byte[] Bytecode { get; }
    public IReadOnlyList<ShmoDefinedPredicate> Defined { get; }
    public IReadOnlyList<PredicateRef> EnsureLinked { get; }
    public IReadOnlyDictionary<PredicateRef, IReadOnlyList<ShmoCallEdge>> CallGraph { get; }
    public IReadOnlyList<QualifiedPredicateRef> QualifiedRefs { get; }

    /// <summary>The compilation mode the <c>.shmo</c> was built in
    /// (<c>--debug</c> vs <c>--release</c>). Defaults to
    /// <see cref="ShmoBuildMode.Release"/> for compatibility with V1
    /// objects that didn't carry the flag.</summary>
    public ShmoBuildMode BuildMode { get; }

    /// <summary>The Shumway version that wrote this object — so a file can
    /// always say which build produced it, whatever happens to the format
    /// later. <see cref="ShumwayVersion.None"/> only for an object built in
    /// memory with the stamp explicitly suppressed.</summary>
    public ShumwayVersion GeneratorVersion { get; }

    /// <summary>ADR-076: how the object was compiled, or null when its rules
    /// version (<see cref="RecipeRules"/>) is not one this engine reads.
    /// A writer writes <see cref="BundleRecipe.Host"/> when it is null.</summary>
    public BundleRecipe? Recipe { get; init; }

    /// <summary>ADR-076: the rules version the object was compiled under.</summary>
    public int RecipeRules { get; init; } = BundleRecipe.CurrentRules;

    /// <summary>The predicates a clause of the module adds clauses to: the
    /// argument of an <c>assert/1</c>, <c>asserta/1</c> or <c>assertz/1</c>
    /// (and Arity's <c>assert/2</c>) written in place. By it the linker tells
    /// a predicate the program fills at run time from one nothing in the
    /// program gives a clause.</summary>
    public IReadOnlyList<PredicateRef> Asserted { get; init; } = System.Array.Empty<PredicateRef>();

    /// <summary><c>true</c> when the module was compiled in
    /// Arity compatibility mode (<c>shumway-compile --arity</c>, or an
    /// in-file <c>:- set_prolog_flag(arity_compat, true)</c> at any
    /// point during the compile). The linker uses it to apply Arity
    /// call semantics to this module's unresolved references: a call to
    /// an undeclared predicate is valid in Arity — it fails if nothing
    /// was asserted — so the linker registers the target as an implicit
    /// empty dynamic predicate instead of erroring.</summary>
    public bool ArityCompat { get; }

    /// <summary>clauses for <c>:- dynamic foo/N.</c>
    /// predicates carried as <see cref="TermCodec"/>-encoded terms
    /// rather than baked into <see cref="Bytecode"/>. The bytecode
    /// can't hold them because the engine has to mutate them at
    /// runtime (assertz / retract / clause/2). At load,
    /// <see cref="PrologEngine.LoadBundle(Bundle)"/> deserialises
    /// each entry and seeds the engine's
    /// <c>_dynamicClauses[fid]</c> store — mirroring exactly what
    /// <see cref="PrologEngine.ConsultString(string)"/> does when
    /// it routes a source-declared dynamic clause to the runtime
    /// store. Empty for V1/V2 objects.</summary>
    public IReadOnlyList<ShmoDynamicSeed> DynamicSeeds { get; }

    /// <summary>the module's static clauses as
    /// <see cref="TermCodec"/>-encoded terms, raw (post-parse, pre-DCG /
    /// pre-MetaTransform / pre-unfold; dynamic-head clauses excluded — those
    /// travel in <see cref="DynamicSeeds"/>). The LTO channel (user decision,
    /// mirroring fat object files): always present, Release included — the
    /// <c>.shmo</c> is an intermediate build artifact; IP stripping applies to
    /// the shipped <c>.shum</c>/exe, not here. The linker uses it for
    /// cross-module link-time optimization (the meta-wrapper unfold's
    /// cross-module driver recompiles affected callers from these clauses), and
    /// it is the substrate for any future LTO pass.</summary>
    public IReadOnlyList<byte[]> ClauseTerms { get; }

    /// <summary>ADR-022 item 1 — the module's embedded native blocks. The
    /// compiler rewrites each <c>{ … }</c> block to a portable
    /// <c>'$native_run'('$nb$…', Vars)</c> dispatch (in <see cref="Bytecode"/> and
    /// <see cref="ClauseTerms"/>); the block's marshalling data travels here, so a
    /// source-stripped bundle can run it. At load
    /// <see cref="PrologEngine.LoadBundle(Bundle)"/> repopulates the engine's block
    /// table from these. Empty for a module with no native blocks.</summary>
    public IReadOnlyList<ShmoNativeBlock> NativeBlocks { get; }

    /// <summary>ADR-023 priming — an in-memory, NON-serialized static-style WAM
    /// snapshot module (a <see cref="CompiledModuleCodec"/>-encoded blob) of this
    /// object's <c>:- dynamic</c>/<c>:- visible</c> predicates' clauses. Populated
    /// by <see cref="ShmoCompiler"/> at compile time so <c>--dump-wam</c> /
    /// <c>--dump-il</c> can show the WAM/IL those predicates run from the first
    /// call (their clauses live in <see cref="DynamicSeeds"/>, so the static
    /// <see cref="Bytecode"/> module is empty for them). Not written to the
    /// <c>.shmo</c>: the runtime rebuilds its own snapshot from the live clauses,
    /// so this is a build-time dump aid only. Null when there are no such
    /// predicates or the object was read back from disk.</summary>
    public byte[]? DynamicSnapshotBytecode { get; set; }

    public ShmoObject(
        string moduleName,
        string source,
        byte[] bytecode,
        IReadOnlyList<ShmoDefinedPredicate> defined,
        IReadOnlyList<PredicateRef> ensureLinked,
        IReadOnlyDictionary<PredicateRef, IReadOnlyList<ShmoCallEdge>> callGraph,
        IReadOnlyList<QualifiedPredicateRef> qualifiedRefs,
        ShmoBuildMode buildMode = ShmoBuildMode.Release,
        IReadOnlyList<ShmoDynamicSeed>? dynamicSeeds = null,
        IReadOnlyList<byte[]>? clauseTerms = null,
        bool arityCompat = false,
        IReadOnlyList<ShmoNativeBlock>? nativeBlocks = null,
        IReadOnlyList<PredicateRef>? nativeFunctions = null,
        string? nativeDecls = null,
        IReadOnlyList<ShmoOperatorDef>? operators = null,
        bool isExportQualified = false,
        IReadOnlyList<PredicateRef>? exports = null,
        IReadOnlyList<ShmoImportEntry>? imports = null,
        IReadOnlyList<ShmoLibraryDep>? libraryDeps = null,
        string? dialect = null,
        ShumwayVersion? generatorVersion = null,
        IReadOnlyList<ShmoFlagSetting>? flags = null,
        IReadOnlyList<Shumway.Compiler.Ast.Term>? initializationGoals = null,
        IReadOnlyList<string>? dynamicLibraries = null,
        IReadOnlyList<Shumway.Compiler.Ast.Term>? metaPredicates = null)
    {
        GeneratorVersion = generatorVersion ?? ShumwayVersion.Current;
        ModuleName = moduleName;
        Source = source;
        Bytecode = bytecode;
        Defined = defined;
        EnsureLinked = ensureLinked;
        CallGraph = callGraph;
        QualifiedRefs = qualifiedRefs;
        BuildMode = buildMode;
        DynamicSeeds = dynamicSeeds ?? System.Array.Empty<ShmoDynamicSeed>();
        ClauseTerms = clauseTerms ?? System.Array.Empty<byte[]>();
        ArityCompat = arityCompat;
        NativeBlocks = nativeBlocks ?? System.Array.Empty<ShmoNativeBlock>();
        NativeFunctions = nativeFunctions ?? System.Array.Empty<PredicateRef>();
        NativeDecls = nativeDecls;
        Operators = operators ?? System.Array.Empty<ShmoOperatorDef>();
        IsExportQualified = isExportQualified;
        Exports = exports ?? System.Array.Empty<PredicateRef>();
        Imports = imports ?? System.Array.Empty<ShmoImportEntry>();
        LibraryDeps = libraryDeps ?? System.Array.Empty<ShmoLibraryDep>();
        Dialect = dialect;
        Flags = flags ?? System.Array.Empty<ShmoFlagSetting>();
        InitializationGoals = initializationGoals ?? System.Array.Empty<Shumway.Compiler.Ast.Term>();
        DynamicLibraries = dynamicLibraries ?? System.Array.Empty<string>();
        MetaPredicates = metaPredicates ?? System.Array.Empty<Shumway.Compiler.Ast.Term>();
    }

    /// <summary>ADR-075, decision 3: the library bundles this module attaches
    /// with <c>:- ensure_loaded(bundle(Name))</c>, by name, in order. The
    /// linker links against each as it does against a <c>--dynlib</c>.</summary>
    public IReadOnlyList<string> DynamicLibraries { get; }

    /// <summary>ADR-040 — the source dialect this module was compiled under
    /// (<c>"swi"</c>, <c>"scryer"</c>, …), or <c>null</c> for Shumway/ISO. Travels
    /// into the bundle so a source-stripped load restores it onto the runtime
    /// manifest, and dialect-sensitive builtins (e.g. <c>atom_concat/3</c>) keep
    /// working for a linked SWI library.</summary>
    public string? Dialect { get; }

    /// <summary>ADR-038 — true when compiled from a two-arg
    /// <c>:- module(Name, [Exports])</c>: every predicate is mangled
    /// <c>Name$x</c> (nothing bare-global) and <see cref="Exports"/> is the
    /// importable surface.</summary>
    public bool IsExportQualified { get; }

    /// <summary>ADR-038 — the importable predicate indicators of an
    /// export-qualified module (bare <c>Name/Arity</c>).</summary>
    public IReadOnlyList<PredicateRef> Exports { get; }

    /// <summary>ADR-038 — this module's resolved import table: each bare
    /// indicator it imported and the export-qualified module providing it. The
    /// <c>.shmo</c> bytecode already mangles these calls to <c>Source$name</c>;
    /// the table travels so a loaded bundle reconstructs the runtime manifest and
    /// its variable-meta-call resolution.</summary>
    public IReadOnlyList<ShmoImportEntry> Imports { get; }

    /// <summary>ADR-038 — the <c>use_module(library(X))</c> dependencies the
    /// linker must satisfy (C-linker resolution). A baked-library dep is replayed
    /// as a directive on load rather than linked.</summary>
    public IReadOnlyList<ShmoLibraryDep> LibraryDeps { get; }

    /// <summary>ADR-024 — the <c>:- native fn/N</c> indicators in this module, so a
    /// source-stripped bundle restores them at load (a native function resolves via
    /// the materializer protocol — P/Invoke or a managed snapshot).</summary>
    public IReadOnlyList<PredicateRef> NativeFunctions { get; }

    /// <summary>ADR-024 — the raw <c>:- c</c> declaration text (prototypes + typedefs)
    /// of this module, re-parsed at load to derive native-call signatures. Null when
    /// the module has no <c>:- c</c> region.</summary>
    public string? NativeDecls { get; }

    /// <summary>Every <c>:- op/3</c> this module's source
    /// executed at compile time, in source order (list-name forms expanded).
    /// Replayed into the engine's operator table by <c>LoadBundle</c> so
    /// runtime term reading in a source-stripped bundle parses with the same
    /// operators the source declared.</summary>
    public IReadOnlyList<ShmoOperatorDef> Operators { get; }

    /// <summary>The <c>set_prolog_flag/2</c> calls this module's load ran, in
    /// order (see <see cref="ShmoFlagSetting"/>). <c>LoadBundle</c> runs them
    /// again, after the module's operators.</summary>
    public IReadOnlyList<ShmoFlagSetting> Flags { get; }

    /// <summary>The module's <c>:- initialization/1</c> goals, in source order,
    /// when it was compiled from the file alone: <c>LoadBundle</c> runs them
    /// once the bundle is in, as a compiled program runs them when it starts.
    /// Compiled through the consult they ran then, and none travel.</summary>
    public IReadOnlyList<Shumway.Compiler.Ast.Term> InitializationGoals { get; }

    /// <summary>ADR-056: the templates this module's <c>meta_predicate</c>
    /// directives declared. The link gives them to the modules that call it,
    /// and the load to the engine.</summary>
    public IReadOnlyList<Shumway.Compiler.Ast.Term> MetaPredicates { get; }

    /// <summary>Compiled through a consult, which knew the declarations of
    /// every module it calls: the link has none to add.</summary>
    internal bool KnewItsCallees { get; init; }

    /// <summary>This object with the recipe of its build (ADR-076).</summary>
    public ShmoObject WithRecipe(BundleRecipe recipe)
        => new ShmoObject(ModuleName, Source, Bytecode, Defined, EnsureLinked, CallGraph,
            QualifiedRefs, BuildMode, DynamicSeeds, ClauseTerms, ArityCompat, NativeBlocks,
            NativeFunctions, NativeDecls, Operators, IsExportQualified, Exports, Imports,
            LibraryDeps, Dialect, GeneratorVersion, Flags, InitializationGoals, DynamicLibraries, MetaPredicates)
        {
            DynamicSnapshotBytecode = DynamicSnapshotBytecode,
            KnewItsCallees = KnewItsCallees,
            Recipe = recipe,
            RecipeRules = BundleRecipe.CurrentRules,
            Asserted = Asserted,
        };

    /// <summary>This object with <paramref name="goal"/> after its
    /// initialization goals.</summary>
    internal ShmoObject WithInitializationGoal(Shumway.Compiler.Ast.Term goal)
    {
        var goals = new List<Shumway.Compiler.Ast.Term>(InitializationGoals) { goal };
        return new ShmoObject(ModuleName, Source, Bytecode, Defined, EnsureLinked, CallGraph,
            QualifiedRefs, BuildMode, DynamicSeeds, ClauseTerms, ArityCompat, NativeBlocks,
            NativeFunctions, NativeDecls, Operators, IsExportQualified, Exports, Imports,
            LibraryDeps, Dialect, GeneratorVersion, Flags, goals, DynamicLibraries, MetaPredicates)
        {
            DynamicSnapshotBytecode = DynamicSnapshotBytecode,
            KnewItsCallees = KnewItsCallees,
            Recipe = Recipe,
            RecipeRules = RecipeRules,
            Asserted = Asserted,
        };
    }
}

/// <summary>ADR-022 — one embedded native block's marshalling data, carried
/// across the compile/load boundary. <see cref="Name"/> is the dispatch atom
/// (<c>'$nb$…'</c>) the bytecode references; <see cref="RawText"/> is the block's
/// statement source (re-parsed to the statement list at load — the C symbol table
/// is not needed at run time, only for the compile-time inference already baked
/// into <see cref="Vars"/>); <see cref="Vars"/> are the marshalled Prolog
/// variables, in argument-register order.</summary>
public sealed class ShmoNativeBlock
{
    public string Name { get; }
    public string RawText { get; }
    public IReadOnlyList<Shumway.Compiler.NativeC.NativeVar> Vars { get; }
    /// <summary>ADR-022 — the scalar `:- c` globals the block reads/writes (mapped
    /// to per-engine persistent storage at load). Carried because the `:- c`
    /// declarations themselves do not travel in the bundle.</summary>
    public IReadOnlyList<Shumway.Compiler.NativeC.NativeScalarGlobal> ScalarGlobals { get; }
    public ShmoNativeBlock(string name, string rawText,
        IReadOnlyList<Shumway.Compiler.NativeC.NativeVar> vars,
        IReadOnlyList<Shumway.Compiler.NativeC.NativeScalarGlobal> scalarGlobals)
    {
        Name = name;
        RawText = rawText;
        Vars = vars;
        ScalarGlobals = scalarGlobals;
    }
}

/// <summary>One <c>:- dynamic foo/N.</c> predicate's source-declared
/// clauses, carried across the compile/load boundary as
/// <see cref="TermCodec"/>-encoded byte blobs. See
/// <see cref="ShmoObject.DynamicSeeds"/>.</summary>
public sealed class ShmoDynamicSeed
{
    public PredicateRef Indicator { get; }
    public IReadOnlyList<byte[]> EncodedClauses { get; }
    /// <summary>True for a <c>:- multifile</c> predicate. Its clauses are
    /// module-rewritten at compile time under their origin module, so the
    /// load path must not record a per-fid seed module for them — several
    /// modules contribute to one fid, and a single module context would
    /// rewrite the other contributors' clauses under the wrong locals.</summary>
    public bool Multifile { get; }
    /// <summary>True for a dynamic predicate whose text has single-sided
    /// rules (<c>Head =&gt; Body</c>). They are compiled code, not clauses of
    /// the seed, and the predicate takes no asserted clause.</summary>
    public bool SingleSided { get; }

    /// <summary>The two flags as the one byte an object and a bundle hold.</summary>
    internal byte Flags => (byte)((Multifile ? 1 : 0) | (SingleSided ? 2 : 0));

    public ShmoDynamicSeed(PredicateRef indicator, IReadOnlyList<byte[]> encodedClauses,
        bool multifile = false, bool singleSided = false)
    {
        Indicator = indicator;
        EncodedClauses = encodedClauses;
        Multifile = multifile;
        SingleSided = singleSided;
    }
}
