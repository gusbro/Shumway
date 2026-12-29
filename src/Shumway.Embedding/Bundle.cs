namespace Shumway.Embedding;

/// <summary>
/// In-memory representation of a Shumway bundle. A bundle bundles the source
/// for one or more named modules into a single deployable unit; the engine's
/// <see cref="PrologEngine.LoadBundle"/> consults each entry as if it had
/// been passed through <see cref="PrologEngine.ConsultString"/> directly.
/// </summary>
public sealed class Bundle
{
    public IReadOnlyList<BundleEntry> Entries { get; }

    /// <summary>names of .NET assemblies (file names,
    /// no path) shipped alongside the bundle that contain
    /// <c>[PrologPredicate]</c>-decorated static methods. The
    /// linker records these so the runtime
    /// <see cref="PrologEngine.LoadBundle(Bundle)"/> path can
    /// auto-register the foreign predicates without the embedder
    /// having to call <c>RegisterPredicates</c> for each type by
    /// hand. Empty for bundles linked without
    /// <c>--foreign-dll</c>.</summary>
    public IReadOnlyList<string> ForeignAssemblies { get; }

    /// <summary>ADR-024 — native C libraries (DLL/.so/.dylib) recorded by the
    /// linker's <c>--native-dll</c>. The runtime
    /// <see cref="PrologEngine.LoadBundle(Bundle)"/> path auto-loads each via
    /// <see cref="PrologEngine.UseNativeLibrary"/> so a <c>:- native</c> function
    /// resolves by P/Invoke without the embedder calling it by hand. Empty for
    /// bundles linked without <c>--native-dll</c>.</summary>
    public IReadOnlyList<string> NativeLibraries { get; }

    /// <summary>Save-state non-null when this bundle was
    /// produced by <see cref="PrologEngine.SaveState"/> rather than
    /// the regular shumway-link path. Carries the sources loaded and the
    /// dynamic clauses; <see cref="PrologEngine.RestoreState"/>
    /// consumes it. Bundles built by shumway-link have this null.</summary>
    public BundleSnapshot? Snapshot { get; }

    /// <summary>The library/archive section: the verbatim <c>.shmo</c>
    /// objects this bundle was assembled from by the <c>shumway-lib</c>
    /// librarian. Empty for bundles produced by the linker / compiler /
    /// <see cref="PrologEngine.SaveState"/> — those store their modules
    /// in <see cref="Entries"/> as post-link runnable form and consume
    /// their <c>.shmo</c> inputs.
    ///
    /// <para>A librarian archive is the dual: it keeps the <em>original</em>
    /// objects so they can be listed and extracted byte-identically, with
    /// no linking or dead-module pruning. It is still directly runnable —
    /// <see cref="PrologEngine.LoadBundle(Bundle)"/> derives a runnable
    /// entry from each member (consulting its source, or loading its
    /// compiled bytecode), so a librarian bundle has no
    /// <see cref="Entries"/> of its own and stores each module exactly
    /// once.</para></summary>
    public IReadOnlyList<BundleArchiveMember> ArchiveMembers { get; }

    public Bundle(IReadOnlyList<BundleEntry> entries)
        : this(entries, foreignAssemblies: null) { }

    public Bundle(
        IReadOnlyList<BundleEntry> entries,
        IReadOnlyList<string>? foreignAssemblies)
        : this(entries, foreignAssemblies, snapshot: null) { }

    public Bundle(
        IReadOnlyList<BundleEntry> entries,
        IReadOnlyList<string>? foreignAssemblies,
        BundleSnapshot? snapshot,
        IReadOnlyList<BundleArchiveMember>? archiveMembers = null,
        IReadOnlyList<string>? nativeLibraries = null,
        ShumwayVersion? generatorVersion = null,
        bool arityCompat = false,
        IReadOnlyList<byte[]>? wasmModules = null,
        IReadOnlyList<string>? engineLibraries = null,
        IReadOnlyList<BundleDynamicLibrary>? dynamicLibraries = null)
    {
        Entries = entries;
        DynamicLibraries = dynamicLibraries ?? Array.Empty<BundleDynamicLibrary>();
        WasmModules = wasmModules ?? Array.Empty<byte[]>();
        EngineLibraries = engineLibraries ?? Array.Empty<string>();
        ForeignAssemblies = foreignAssemblies ?? Array.Empty<string>();
        Snapshot = snapshot;
        ArchiveMembers = archiveMembers ?? Array.Empty<BundleArchiveMember>();
        NativeLibraries = nativeLibraries ?? Array.Empty<string>();
        GeneratorVersion = generatorVersion ?? ShumwayVersion.Current;
        ArityCompat = arityCompat;
    }

    /// <summary><c>true</c> when any linked module was compiled in Arity
    /// compatibility mode. <see cref="PrologEngine.LoadBundle(Bundle)"/>
    /// then sets <c>arity_compat</c> and <c>unknown=fail</c> — an Arity
    /// program expects a call to an undefined (or abolished) predicate to
    /// FAIL, and separate compilation must not lose that.</summary>
    public bool ArityCompat { get; }

    /// <summary>Relocatable wasm modules (<c>shumway-link --wasm</c>) compiled
    /// from this bundle's static predicates: opaque here, installed by a
    /// wasm tier when one is attached (<see
    /// cref="WasmPromotionStore.InstallPendingBundles"/>) and ignored by
    /// every other host. Empty unless the link asked for them.</summary>
    public IReadOnlyList<byte[]> WasmModules { get; }

    /// <summary>The engine's own libraries (clpfd, coroutining, ...) this
    /// bundle's code calls: <see cref="PrologEngine.LoadBundle(Bundle)"/>
    /// loads each, from its own baked bundle, before this one's code. Not
    /// linked in, so a library is loaded once however many bundles need it.
    /// </summary>
    public IReadOnlyList<string> EngineLibraries { get; }

    /// <summary>ADR-075, decisions 5 and 6: the dynamic libraries this bundle
    /// was linked against (<c>shumway-link --dynlib</c>), each with the
    /// predicates the bundle calls from it. Loading the bundle attaches each
    /// library, checks that it still offers them, and brings in the modules
    /// that define them, before this bundle's code.</summary>
    public IReadOnlyList<BundleDynamicLibrary> DynamicLibraries { get; }

    /// <summary>The same bundle carrying <paramref name="wasmModules"/>.
    /// </summary>
    public Bundle WithWasmModules(IReadOnlyList<byte[]> wasmModules)
        => new(Entries, ForeignAssemblies, Snapshot, ArchiveMembers, NativeLibraries,
               GeneratorVersion, ArityCompat, wasmModules, EngineLibraries, DynamicLibraries)
        {
            Recipe = Recipe,
            RecipeRules = RecipeRules,
        };

    /// <summary>This bundle with the recipe of its build (ADR-076).</summary>
    public Bundle WithRecipe(BundleRecipe recipe)
        => new(Entries, ForeignAssemblies, Snapshot, ArchiveMembers, NativeLibraries,
               GeneratorVersion, ArityCompat, WasmModules, EngineLibraries, DynamicLibraries)
        {
            Recipe = recipe,
            RecipeRules = BundleRecipe.CurrentRules,
        };

    /// <summary>ADR-076: how the bundle was built, or null when its rules
    /// version (<see cref="RecipeRules"/>) is not one this engine reads.
    /// A writer writes <see cref="BundleRecipe.Host"/> when it is null.</summary>
    public BundleRecipe? Recipe { get; init; }

    /// <summary>ADR-076: the rules version the bundle was built under.</summary>
    public int RecipeRules { get; init; } = BundleRecipe.CurrentRules;

    /// <summary>The Shumway version that wrote this bundle. Every writer
    /// stamps it, so a <c>.shum</c> can always say which build produced it —
    /// what a future format change needs in order to diagnose an old file
    /// instead of only rejecting it.</summary>
    public ShumwayVersion GeneratorVersion { get; }
}

/// <summary>A dynamic library a bundle was linked against, by the name it is
/// found by (<c>Name.shum</c> on the library search path or next to the
/// bundle), and the predicates the bundle calls from it: by their module
/// (<c>m:p/1</c>), or with an empty module for a call by name.</summary>
public sealed class BundleDynamicLibrary
{
    public BundleDynamicLibrary(string name, IReadOnlyList<QualifiedPredicateRef> uses)
    {
        Name = name;
        Uses = uses;
    }

    public string Name { get; }
    public IReadOnlyList<QualifiedPredicateRef> Uses { get; }
}

/// <summary>One member of a <c>shumway-lib</c> librarian archive: the
/// verbatim bytes of a <c>.shmo</c> compiled-object file plus the original
/// file name it was added under. The librarian stores objects unchanged so
/// <c>shumway-lib extract</c> reproduces the exact input <c>.shmo</c> and
/// <c>shumway-lib list</c> can report each module's metadata; the engine
/// derives a runnable <see cref="BundleEntry"/> from
/// <see cref="ShmoBytes"/> at load time. See
/// <see cref="Bundle.ArchiveMembers"/>.</summary>
public sealed class BundleArchiveMember
{
    /// <summary>The file name (no directory) this object was added under;
    /// <c>extract</c> writes the member back out under this name. Carried
    /// only for ergonomics — the archive keys members by module name.</summary>
    public string FileName { get; }

    /// <summary>The complete, unmodified <c>.shmo</c> byte image
    /// (<see cref="ShmoReader"/> / <see cref="ShmoWriter"/> round-trip).</summary>
    public byte[] ShmoBytes { get; }

    public BundleArchiveMember(string fileName, byte[] shmoBytes)
    {
        FileName = fileName;
        ShmoBytes = shmoBytes;
    }
}

/// <summary>One module inside a bundle: its name, the original Prolog source,
/// and an optional pre-compiled bytecode payload. The source includes its
/// own <c>:- module(name).</c> directive (if any) so loading round-trips
/// through the standard consult path. The compiled payload is the
/// <see cref="CompiledModuleCodec"/> output for the module's clauses; when
/// present, future runtime paths can use it to skip parser / compiler work
/// at consult time.
///
/// <para><see cref="CompiledIl"/> optionally holds a persisted
/// .NET assembly (.dll bytes) emitted by
/// <c>Shumway.Compiler.Il.PersistedIlBuilder</c>. When present, the load
/// path resolves each emitted predicate's <c>MethodInfo</c> and binds it
/// directly as a <c>PredicateDelegate</c>, skipping the IL emission
/// pass that warms <see cref="PrologEngine.IlPromotion"/> from the
/// bytecode blob alone.</para></summary>
public sealed class BundleEntry
{
    public string ModuleName { get; }
    public string Source { get; }
    public byte[]? CompiledBytecode { get; }
    public byte[]? CompiledIl { get; }

    /// <summary>patch table for <see cref="CompiledIl"/>.
    /// Encoded via <see cref="IlPatchSiteCodec.Encode"/>. The persisted
    /// .dll bakes every atom-id / functor-id / resume-marker constant
    /// as a unique sentinel int (drawn from a reserved range); the
    /// patch table records each sentinel's absolute byte offset within
    /// <see cref="CompiledIl"/> along with the build-time name+arity.
    /// <see cref="PrologEngine.LoadBundle"/> reads the table, interns
    /// each name in the current process to get the runtime id, and
    /// overwrites the four bytes at the recorded offset before
    /// <c>Assembly.Load</c>. Empty for bundles built without persisted IL
    /// or without IL.</summary>
    public byte[]? CompiledIlPatches { get; }

    /// <summary>per-method (slot, name, arity, method-name)
    /// table for the persisted IL. <see cref="PrologEngine.LoadBundle"/>
    /// uses this to register each delegate under the
    /// <em>runtime</em>-process functor id (intern name+arity in the
    /// current process), rather than the build-time id encoded in the
    /// method name (which doesn't match cross-process). Encoded via
    /// <see cref="IlPersistedEntryCodec.Encode"/>.</summary>
    public byte[]? CompiledIlEntries { get; }

    /// <summary>per-predicate visibility list. Carries
    /// over the <see cref="ShmoObject.Defined"/> from each contributing
    /// .shmo. Used by <see cref="PrologEngine.LoadBundle(Bundle)"/>
    /// when the source is stripped: the engine has no source to
    /// re-consult, so it consults <em>this</em> list to know which
    /// predicates are public, which are dynamic, and which are local
    /// (mangled) — then plugs the entry's pre-compiled bytecode
    /// straight into the static link region. Empty list is fine for
    /// hand-built bundles or older formats that didn't persist it;
    /// the source-less load path is gated on this list being non-
    /// empty.</summary>
    public IReadOnlyList<ShmoDefinedPredicate> Defined { get; }

    /// <summary>clauses for <c>:- dynamic foo/N.</c>
    /// predicates carried as <see cref="TermCodec"/>-encoded blobs.
    /// See <see cref="ShmoObject.DynamicSeeds"/> for rationale.
    /// <see cref="PrologEngine.LoadBundle(Bundle)"/> deserialises each
    /// blob and seeds the engine's <c>_dynamicClauses[fid]</c> so
    /// assertz / retract / clause/2 see the source-declared
    /// initial clauses exactly as they would under
    /// <see cref="PrologEngine.ConsultString(string)"/>.</summary>
    public IReadOnlyList<ShmoDynamicSeed> DynamicSeeds { get; }

    /// <summary>ADR-022 — this module's embedded native blocks (marshalling data
    /// for each <c>{ … }</c> block, keyed by its dispatch atom). At load
    /// <see cref="PrologEngine.LoadBundle(Bundle)"/> repopulates the engine's block
    /// table so a source-stripped bundle runs the blocks. See
    /// <see cref="ShmoObject.NativeBlocks"/>.</summary>
    public IReadOnlyList<ShmoNativeBlock> NativeBlocks { get; }

    public BundleEntry(
        string moduleName, string source,
        byte[]? compiledBytecode = null,
        byte[]? compiledIl = null,
        IReadOnlyList<ShmoDefinedPredicate>? defined = null,
        byte[]? compiledIlPatches = null,
        byte[]? compiledIlEntries = null,
        IReadOnlyList<ShmoDynamicSeed>? dynamicSeeds = null,
        IReadOnlyList<ShmoNativeBlock>? nativeBlocks = null,
        IReadOnlyList<PredicateRef>? nativeFunctions = null,
        string? nativeDecls = null,
        IReadOnlyList<ShmoOperatorDef>? operators = null,
        bool isExportQualified = false,
        IReadOnlyList<PredicateRef>? exports = null,
        IReadOnlyList<ShmoImportEntry>? imports = null,
        string? dialect = null,
        IReadOnlyList<byte[]>? clauseTerms = null,
        IReadOnlyList<ShmoFlagSetting>? flags = null,
        IReadOnlyList<Shumway.Compiler.Ast.Term>? initializationGoals = null,
        IReadOnlyList<Shumway.Compiler.Ast.Term>? metaPredicates = null)
    {
        ModuleName = moduleName;
        Source = source;
        CompiledBytecode = compiledBytecode;
        CompiledIl = compiledIl;
        CompiledIlPatches = compiledIlPatches;
        CompiledIlEntries = compiledIlEntries;
        Defined = defined ?? Array.Empty<ShmoDefinedPredicate>();
        DynamicSeeds = dynamicSeeds ?? Array.Empty<ShmoDynamicSeed>();
        NativeBlocks = nativeBlocks ?? Array.Empty<ShmoNativeBlock>();
        NativeFunctions = nativeFunctions ?? Array.Empty<PredicateRef>();
        NativeDecls = nativeDecls;
        Operators = operators ?? Array.Empty<ShmoOperatorDef>();
        IsExportQualified = isExportQualified;
        Exports = exports ?? Array.Empty<PredicateRef>();
        Imports = imports ?? Array.Empty<ShmoImportEntry>();
        Dialect = dialect;
        ClauseTerms = clauseTerms ?? Array.Empty<byte[]>();
        Flags = flags ?? Array.Empty<ShmoFlagSetting>();
        InitializationGoals = initializationGoals ?? Array.Empty<Shumway.Compiler.Ast.Term>();
        MetaPredicates = metaPredicates ?? Array.Empty<Shumway.Compiler.Ast.Term>();
    }

    /// <summary>The same entry with another compiled payload.</summary>
    internal BundleEntry WithCompiledBytecode(byte[]? compiledBytecode) => new(
        ModuleName, Source, compiledBytecode, CompiledIl, Defined, CompiledIlPatches,
        CompiledIlEntries, DynamicSeeds, NativeBlocks, NativeFunctions, NativeDecls, Operators,
        IsExportQualified, Exports, Imports, Dialect, ClauseTerms, Flags, InitializationGoals,
        MetaPredicates);

    /// <summary>ADR-056: the templates of the module's <c>meta_predicate</c>
    /// directives (<see cref="ShmoObject.MetaPredicates"/>).</summary>
    public IReadOnlyList<Shumway.Compiler.Ast.Term> MetaPredicates { get; }

    /// <summary>The module's raw static clauses (<see cref="TermCodec"/>
    /// blobs, the <see cref="ShmoObject.ClauseTerms"/> of its object), so a
    /// source-less load answers <c>clause/2</c> and <c>listing/1</c> exactly
    /// as the consult of the same source does. Empty under <c>--strip</c>:
    /// that is the one way to ship a module without its clauses.</summary>
    public IReadOnlyList<byte[]> ClauseTerms { get; }

    /// <summary>ADR-040 — the source dialect this module was compiled under
    /// (<c>"swi"</c>, …), or null for Shumway/ISO. Restored onto the runtime
    /// manifest at <c>LoadBundle</c> so dialect-sensitive builtins keep working
    /// for a linked, source-stripped library.</summary>
    public string? Dialect { get; }

    /// <summary>ADR-038 — the module was compiled export-qualified
    /// (<c>:- module(Name, [Exports])</c>): its predicates are mangled and only
    /// <see cref="Exports"/> is importable. Reconstructed into the runtime
    /// <see cref="ModuleManifest"/> at load.</summary>
    public bool IsExportQualified { get; }

    /// <summary>ADR-038 — the export surface of an export-qualified module.</summary>
    public IReadOnlyList<PredicateRef> Exports { get; }

    /// <summary>ADR-038 — the module's resolved import table (bare indicator →
    /// source module), so a loaded bundle reconstructs variable-meta-call
    /// import resolution.</summary>
    public IReadOnlyList<ShmoImportEntry> Imports { get; }

    /// <summary>ADR-024 — the module's <c>:- native</c> indicators (see
    /// <see cref="ShmoObject.NativeFunctions"/>).</summary>
    public IReadOnlyList<PredicateRef> NativeFunctions { get; }

    /// <summary>ADR-024 — the module's raw <c>:- c</c> declaration text (see
    /// <see cref="ShmoObject.NativeDecls"/>).</summary>
    public string? NativeDecls { get; }

    /// <summary>The module's <c>:- op/3</c> definitions
    /// (see <see cref="ShmoObject.Operators"/>), replayed into the engine's
    /// operator table at <c>LoadBundle</c>.</summary>
    public IReadOnlyList<ShmoOperatorDef> Operators { get; }

    /// <summary>The module's <c>:- set_prolog_flag/2</c> directives (see
    /// <see cref="ShmoObject.Flags"/>), applied at <c>LoadBundle</c>.</summary>
    public IReadOnlyList<ShmoFlagSetting> Flags { get; }

    /// <summary>The module's <c>:- initialization/1</c> goals (see
    /// <see cref="ShmoObject.InitializationGoals"/>), run at <c>LoadBundle</c>.</summary>
    public IReadOnlyList<Shumway.Compiler.Ast.Term> InitializationGoals { get; }
}
