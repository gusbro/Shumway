using System.Collections.Immutable;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Lexer;
using Shumway.Compiler.Parsing;
using Shumway.Compiler.Wam;
using Shumway.Core;
using Shumway.Interpreter;

namespace Shumway.Embedding;

/// <summary>
/// The bundle loader (extracted component): .shum loading (source-carrying
/// and precompiled-bytecode entries, archive members, dynamic seeds,
/// operators, native-interop restore), persisted Tier-1 IL (patching,
/// process-wide assembly cache, delegate registration), the shared static
/// link cache, the link-time Call-to-CallIl rewrites, and the Arity
/// save/restore state snapshots. First-stage extraction: back-references
/// the owning engine (E); the seam narrows in a later pass.
/// </summary>
internal sealed class BundleLoader
{
    private readonly PrologEngine E;
    public BundleLoader(PrologEngine engine) => E = engine;

    /// <summary>Loads a Shumway bundle (.shum) from disk and consults every
    /// module inside it. Equivalent to calling <see cref="ConsultString"/>
    /// for each entry in the bundle's manifest, in order. Throws
    /// <see cref="InvalidDataException"/> if the file isn't a valid
    /// bundle.</summary>
    public void LoadBundle(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Bundle bundle = BundleReader.ReadFromFile(path);
        // pass the bundle's directory so the foreign-
        // assembly auto-loader can find sibling DLLs (the typical
        // `myapp.shum` + `MyForeigns.dll` layout).
        LoadBundleCore(bundle, System.IO.Path.GetDirectoryName(
            System.IO.Path.GetFullPath(path)));
    }

    /// <summary>Loads an in-memory <see cref="Bundle"/> into this engine —
    /// useful for tests and for in-process pipelines that prefer not to
    /// round-trip through disk. Entries that carry a pre-compiled
    /// bytecode blob get their IL-eligible
    /// predicates eagerly warmed via <see cref="E.IlPromotion"/>'s
    /// <c>Warm</c> path; the precompiled clause list is cached on
    /// <see cref="PrecompiledClauseCache"/> so subsequent query setups
    /// can skip the WAM compile for those clauses.</summary>
    public void LoadBundle(Bundle bundle) => LoadBundleCore(bundle, bundleDir: null);

    /// <summary>The modules the last bundle load brought in. Set as the load
    /// finishes, so a nested load (an entry importing another bundle) has
    /// already set and spent its own.</summary>
    internal IReadOnlyList<string> LastLoadedModules { get; private set; } = Array.Empty<string>();

    /// <summary>ADR-038 §4: what loading <paramref name="bundle"/> loads
    /// before its own code, without loading the bundle.</summary>
    internal void LoadLibraryDependencies(Bundle bundle)
    {
        var members = new List<ShmoObject>(bundle.ArchiveMembers.Count);
        foreach (var member in bundle.ArchiveMembers)
            members.Add(ShmoReader.FromBytes(member.ShmoBytes));
        LoadMissingLibraries(members);
    }

    /// <summary>ADR-038 §4: loads each library a member of an archive imports
    /// that the archive does not hold and the engine has not loaded, through
    /// use_module(library(X)), before the archive's code. The archive holds a
    /// library when a member module is named like it. A library bundle a
    /// member attaches is attached first, found next to the archive or on the
    /// library search path (ADR-075, decision 3).</summary>
    private void LoadMissingLibraries(IReadOnlyList<ShmoObject> members, string? bundleDir = null)
    {
        var held = new List<string>();
        foreach (var member in members)
            if (_archiveModulesLoading.Add(member.ModuleName)) held.Add(member.ModuleName);
        try
        {
            foreach (var member in members)
                foreach (string library in member.DynamicLibraries)
                    E.AttachLinkedLibrary(
                        new BundleDynamicLibrary(library, Array.Empty<QualifiedPredicateRef>()), bundleDir);
            foreach (var member in members)
                foreach (var dep in member.LibraryDeps)
                {
                    // An archive further up the load (A imports B, B imports
                    // A) is on its way: loading it again would not end.
                    if (dep.Baked || _archiveModulesLoading.Contains(dep.LibName)
                        || E._modules.ContainsKey(dep.LibName)
                        || LibraryBundles.IsEngineLibrary(dep.LibName))
                        continue;
                    E.ExecuteUseModuleDirective(
                        new CompoundTerm("library", new Term[] { new AtomTerm(dep.LibName) }));
                }
        }
        finally
        {
            foreach (string module in held) _archiveModulesLoading.Remove(module);
        }
    }

    // The modules of the archives whose dependencies are loading.
    private readonly HashSet<string> _archiveModulesLoading = new(StringComparer.Ordinal);

    /// <summary>ADR-035 — write a bundle entry's embedded source to a stable file the
    /// debugger can open, and return its full path. Named for the module so
    /// <see cref="Shumway.Core.DebugSiteTable"/>'s base-name file identity matches the
    /// breakpoint a user draws on it. This is the exact text the module was compiled from —
    /// which is the whole point of preferring it to a same-named <c>.pl</c> on disk that may
    /// have drifted.
    ///
    /// <para>All of a program's modules share one directory, keyed by the executable (not the
    /// process id): re-running the same binary materialises to the same paths, so the debugger
    /// reuses its source windows and the breakpoints bound to those paths survive the new run —
    /// instead of opening a second identical window per module and orphaning every breakpoint
    /// (which is what a per-process directory did). One directory per program, N files for N
    /// modules — not N directories.</para>
    ///
    /// <para>The file is made read-only. There is no hot relinking — an edit here could not
    /// reach the running code, so it would only diverge silently from what executes. (The day
    /// we can reload edited source, drop the read-only flag.) If the module's source changed
    /// since a prior run (a recompile), the file is rewritten in place at the same path.</para></summary>
    private static string MaterialiseDebugSource(string moduleName, string source)
    {
        // ADR-035 — write consistent line endings. The embedded source can carry mixed
        // CRLF/LF (a file edited on more than one platform), and the debugger's editor flags
        // that on open. Normalising CRLF -> LF -> CRLF removes the mix without moving any line:
        // every `\n` boundary the compiler counted the stop-site lines against is preserved, so
        // breakpoints and the entry stop still land where they should.
        string normalised = source.Replace("\r\n", "\n").Replace("\n", "\r\n");

        // One directory for the whole program, keyed by the executable path; the file keeps its
        // clean "<module>.pl" name — the window title, and the base name the DebugSiteTable
        // matches stop sites against.
        string dir = Path.Combine(Path.GetTempPath(), "shumway-debug", ProgramKey());
        Directory.CreateDirectory(dir);

        var safe = new char[moduleName.Length == 0 ? 1 : moduleName.Length];
        char[] invalid = Path.GetInvalidFileNameChars();
        if (moduleName.Length == 0) safe[0] = '_';
        for (int i = 0; i < moduleName.Length; i++)
            safe[i] = Array.IndexOf(invalid, moduleName[i]) >= 0 ? '_' : moduleName[i];
        string path = Path.Combine(dir, new string(safe) + ".pl");

        try
        {
            bool exists = File.Exists(path);
            // Rewrite only when the text actually changed (a recompile) — a read of a read-only
            // file is fine; the write needs the flag cleared first.
            if (!exists || File.ReadAllText(path) != normalised)
            {
                if (exists)
                {
                    var a = File.GetAttributes(path);
                    if ((a & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
                }
                File.WriteAllText(path, normalised);
            }

            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) == 0)
                File.SetAttributes(path, attrs | FileAttributes.ReadOnly);
        }
        catch (IOException) { /* open in the debugger, same content — the path is what we need */ }
        catch (UnauthorizedAccessException) { /* already read-only from a prior run */ }
        return path;
    }

    /// <summary>A short, stable (cross-process) key for the program, so all of its modules share
    /// one materialised-source directory that re-runs of the same binary reuse. The executable
    /// path (SHA-256, not <see cref="string.GetHashCode"/> — that is randomised per process, so
    /// it would give a different directory every run and defeat the whole point).</summary>
    private static string ProgramKey()
    {
        string exe = Environment.ProcessPath ?? AppContext.BaseDirectory ?? "shumway";
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(exe));
        var sb = new System.Text.StringBuilder(16);
        for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2"));
        return sb.ToString();
    }

    /// <summary>ADR-035 — does this entry's bytecode carry the baked debug side tables (was it
    /// compiled <see cref="ShmoBuildMode.Debuggable"/>)? Decodes the module and looks for any
    /// stop site — a real module compiled debuggable always has some (even a fact gets one).
    /// Called only for an entry that carries its text, so the decode cost is never on the load
    /// of one without; the decode re-interns the sites, which is idempotent with the load that
    /// follows. The answer is kept: a load asks it more than once.</summary>
    private static bool EntryCarriesDebugWam(BundleEntry entry)
    {
        if (entry.CompiledBytecode is not { Length: > 0 }) return false;
        if (s_debugWam.TryGetValue(entry, out var known)) return known.Value;
        bool found = false;
        try
        {
            var module = CompiledModuleCodec.Decode(entry.CompiledBytecode);
            foreach (var pred in module.Predicates)
                if (pred.DebugStops.Count > 0) { found = true; break; }
        }
        catch (Exception) { /* undecodable → not a debug entry we can use directly */ }
        s_debugWam.AddOrUpdate(entry, new System.Runtime.CompilerServices.StrongBox<bool>(found));
        return found;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        BundleEntry, System.Runtime.CompilerServices.StrongBox<bool>> s_debugWam = new();

    /// <summary>Does this entry load from its code? Release code does, whatever text it
    /// carries: the text is there to be read (<c>shumway-compile --with-source</c>), in a
    /// debug session too. Debuggable code does in a debug session. Outside one it cannot be
    /// debugged and only runs slower, so when the entry carries the text that debug build
    /// compiled, the text is consulted, as code that can be promoted (ADR-035); without
    /// it the debug code runs. An entry with no code of its own (no defined list: a bundle
    /// written from sources) is consulted from its text.</summary>
    private bool LoadsFromBytecode(BundleEntry entry)
        => entry.CompiledBytecode is not null && entry.Defined.Count > 0
           && (E._flags.DebugCodegen || string.IsNullOrEmpty(entry.Source)
               || !EntryCarriesDebugWam(entry));

    /// <summary>Arity programs assume unknown=fail (a call to a predicate
    /// nothing defined or asserted just fails). Applied when a loaded
    /// bundle carries the Arity bit — separate compilation must not lose
    /// the CALL semantics the sources were written against. The mode goes
    /// on with it (ADR-040): the program reads at run time text written as
    /// its sources are. A file consulted after the load is read under the
    /// mode too; a host with standard files to consult sets the flag off.</summary>
    private void ApplyArityRuntimeFlags()
    {
        // As set_prolog_flag(arity_compat, true) does.
        E._flags.TurnOnArityCompat();
        E.UseArityStreamDefaults(true);
        E._arityProgramLoaded = true;
    }

    // Nothing linked these: what a member imports whole from another module,
    // here or loaded, and the meta-predicates it calls there, are resolved as
    // a link does.
    private IReadOnlyList<ShmoObject> ResolveMembers(IReadOnlyList<ShmoObject> members)
    {
        var exports = new Dictionary<string, IReadOnlyList<PredicateRef>>(StringComparer.Ordinal);
        var reExports = new Dictionary<string, IReadOnlyList<ShmoImportEntry>>(StringComparer.Ordinal);
        var metas = new LinkMetaTemplates();
        foreach (var member in members)
            foreach (var dep in member.LibraryDeps)
            {
                if (exports.ContainsKey(dep.LibName)
                    || !E._modules.TryGetValue(dep.LibName, out var loaded) || !loaded.IsExportQualified)
                    continue;
                var offered = new List<PredicateRef>(loaded.ExportFunctors.Count);
                var from = new List<ShmoImportEntry>();
                foreach (int fid in loaded.ExportFunctors)
                {
                    if (E.ExportProvider(dep.LibName, fid) is not { } provider) continue;
                    var (name, arity) = Shumway.Core.FunctorTable.Lookup(fid);
                    var p = new PredicateRef(Shumway.Core.AtomTable.GetById(name)?.Name ?? "", arity);
                    offered.Add(p);
                    if (provider != dep.LibName) from.Add(new ShmoImportEntry(p, provider));
                }
                exports[dep.LibName] = offered;
                reExports[dep.LibName] = from;
                metas.Add(dep.LibName, exportQualified: true, Array.Empty<ShmoDefinedPredicate>(),
                    E.MetaTemplatesOf(dep.LibName));
            }
        return ShmoLinker.ResolveImportAllDeps(members, exports, reExports, metas,
            (severity, _, message, _) => { if (severity != LinkSeverity.Info) E.Warn("warning: " + message); });
    }

    // A text that is consulted imports what is loaded by then: the modules of
    // the bundle it imports from come before it, as when its file was the one
    // consulted. The order is the bundle's for the rest.
    private IReadOnlyList<BundleEntry> ImportedFirst(IReadOnlyList<BundleEntry> entries)
    {
        bool consults = false;
        var byModule = new Dictionary<string, BundleEntry>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            byModule.TryAdd(entry.ModuleName, entry);
            consults |= entry.Imports.Count > 0 && !LoadsFromBytecode(entry);
        }
        if (!consults) return entries;
        var ordered = new List<BundleEntry>(entries.Count);
        var seen = new HashSet<BundleEntry>();
        var pending = new Stack<(BundleEntry Entry, int Next)>();
        foreach (var root in entries)
        {
            if (!seen.Add(root)) continue;
            pending.Push((root, 0));
            while (pending.Count > 0)
            {
                var (entry, next) = pending.Pop();
                if (next == entry.Imports.Count) { ordered.Add(entry); continue; }
                pending.Push((entry, next + 1));
                if (byModule.TryGetValue(entry.Imports[next].Source, out var source) && seen.Add(source))
                    pending.Push((source, 0));
            }
        }
        return ordered;
    }

    // Before any module of the bundle comes in: a public predicate two of them
    // declare, or one of them and a module of the engine. A module consulted
    // from its text is checked by its consult.
    private void RefuseSecondPublicOwners(IReadOnlyList<BundleEntry> entries)
    {
        var owners = new Dictionary<int, string>();
        foreach (var entry in entries)
        {
            if (!LoadsFromBytecode(entry)) continue;
            var publics = new List<int>();
            foreach (var d in entry.Defined)
                if (d.Visibility == PredicateVisibility.Public)
                    publics.Add(Shumway.Core.FunctorTable.Intern(
                        Shumway.Core.AtomTable.Intern(d.Indicator.Name, permanent: true).Id, d.Indicator.Arity));
            E.RefuseSecondPublicOwner(entry.ModuleName, publics, multifile: null,
                replaces: _ => E._arityProgramLoaded);
            foreach (int fid in publics)
                if (!owners.TryAdd(fid, entry.ModuleName) && owners[fid] != entry.ModuleName)
                    throw new InvalidOperationException(
                        PrologEngine.SecondPublicOwner(entry.ModuleName, owners[fid], fid));
        }
    }

    // The RequiresUnreferencedCode call below (RegisterForeignAssembly) is reached
    // only for a bundle that declares foreign assemblies — a deployment that must
    // ship those DLLs beside the bundle anyway, and therefore cannot rely on
    // trimming to reason about them. Propagating the attribute instead would brand
    // every LoadBundle trim-unsafe, including the overwhelming majority of bundles
    // that declare none (a browser bundle can declare none at all).
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Only reached when the bundle declares foreign assemblies, "
        + "which are loaded from disk beside it and are outside the trimmer's view "
        + "by construction.")]
    /// <param name="deferredInitialization">When given, the entries'
    /// initialization goals are added to it, for the caller to run, instead of
    /// run here.</param>
    internal void LoadBundleCore(Bundle bundle, string? bundleDir,
        List<(Shumway.Compiler.Ast.Term Goal, string Module)>? deferredInitialization = null)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        // A bundle linked from Arity modules expects Arity call semantics:
        // a call to an undefined (or abolished) predicate fails. Set the
        // flags before any entry loads; an explicit later
        // set_prolog_flag(unknown, _) still overrides.
        if (bundle.ArityCompat) ApplyArityRuntimeFlags();
        // Whether the code was compiled under arity_compat: the bundle says,
        // and an archive member says for itself.
        bool arityCode = bundle.ArityCompat;
        // auto-register every foreign DLL the linker
        // recorded into the bundle. Each entry is a filename only;
        // we look for it adjacent to the bundle file first, then
        // alongside the executable (AppContext.BaseDirectory), then
        // fall back to the runtime's normal Assembly.Load resolution.
        // A missing DLL throws — same loudness as a missing predicate
        // would surface at first call.
        foreach (var asmName in bundle.ForeignAssemblies)
        {
            string? resolved = PrologEngine.ResolveForeignAssemblyPath(asmName, bundleDir);
            if (resolved is null)
                throw new FileNotFoundException(
                    $"Bundle declared a foreign assembly '{asmName}' but no matching file "
                    + "was found next to the bundle, next to the executable, or via the "
                    + "default Assembly.Load probe path.",
                    asmName);
            E.RegisterForeignAssembly(resolved);
        }
        // ADR-024 — native C libraries (--native-dll): load each so a `:- native`
        // function resolves by P/Invoke. Probed like a foreign assembly (next to
        // the bundle / executable), then the OS loader's default search.
        foreach (var libName in bundle.NativeLibraries)
        {
            string probe = PrologEngine.ResolveForeignAssemblyPath(libName, bundleDir) ?? libName;
            E.UseNativeLibrary(probe);
        }
        // The engine's own libraries the code calls, each from its own baked
        // bundle, before this bundle's code.
        foreach (var libName in bundle.EngineLibraries)
            E.UseEngineLibrary(libName);
        // ADR-075, decision 6: the libraries the bundle was linked against are
        // attached, what it uses of each is checked, and the modules that
        // define it are brought in, before this bundle's code.
        foreach (var library in bundle.DynamicLibraries)
            E.AttachLinkedLibrary(library, bundleDir);
        // A shumway-lib librarian archive stores its modules as verbatim
        // .shmo objects (bundle.ArchiveMembers) rather than post-link
        // Entries. Derive a runnable entry from each — exactly the fields a
        // .shmo carries that the per-entry load path below needs — and run it
        // through the same machinery, so an archive loads identically to
        // consulting each object's source / loading its compiled bytecode.
        // No linking or pruning happens: every member is kept verbatim.
        IReadOnlyList<BundleEntry> effectiveEntries = bundle.Entries;
        if (bundle.ArchiveMembers.Count > 0)
        {
            var members = new List<ShmoObject>(bundle.ArchiveMembers.Count);
            foreach (var member in bundle.ArchiveMembers)
            {
                var shmo = ShmoReader.FromBytes(member.ShmoBytes);
                members.Add(shmo);
                // librarian archives keep the per-object flag — any Arity
                // member switches the runtime to Arity call semantics.
                if (shmo.ArityCompat) { ApplyArityRuntimeFlags(); arityCode = true; }
            }
            LoadMissingLibraries(members, bundleDir);
            var combined = new List<BundleEntry>(
                bundle.Entries.Count + bundle.ArchiveMembers.Count);
            combined.AddRange(bundle.Entries);
            foreach (var shmo in ResolveMembers(members))
                combined.Add(new BundleEntry(
                    shmo.ModuleName, shmo.Source,
                    compiledBytecode: shmo.Bytecode,
                    compiledIl: null,
                    defined: shmo.Defined,
                    compiledIlPatches: null,
                    compiledIlEntries: null,
                    dynamicSeeds: shmo.DynamicSeeds,
                    nativeBlocks: shmo.NativeBlocks,
                    operators: shmo.Operators,
                    flags: shmo.Flags,
                    initializationGoals: shmo.InitializationGoals,
                    isExportQualified: shmo.IsExportQualified,
                    exports: shmo.Exports,
                    imports: shmo.Imports,
                    dialect: shmo.Dialect,
                    clauseTerms: shmo.ClauseTerms,
                    metaPredicates: shmo.MetaPredicates));
            effectiveEntries = combined;
        }
        // A bundle may bake a precompiled `$prelude` entry (shumway-link
        // --exe / --stdlib) so a bare engine (FromBundle / the generated
        // --exe) gets the prelude without compiling it. A normal engine
        // already consulted the prelude in its constructor, so that entry is
        // redundant here — drop it to avoid a double install.
        if (E._modules.ContainsKey(Prelude.ModuleName)
            && effectiveEntries.Any(e => e.ModuleName == Prelude.ModuleName))
        {
            effectiveEntries = effectiveEntries
                .Where(e => e.ModuleName != Prelude.ModuleName).ToList();
        }
        RefuseSecondPublicOwners(effectiveEntries);
        effectiveEntries = ImportedFirst(effectiveEntries);
        foreach (var entry in effectiveEntries)
        {
            // replay the entry's `:- op/3` definitions before loading it.
            // ADR-046 — into the MODULE'S own layer, not the global table
            // (a bundle module's private syntax must not change how later
            // user text parses). A '*'-suffixed type marks an exported op:
            // it is also re-advertised so a post-load use_module of this
            // module installs it in the importer, and — bare-global modules
            // aside — a directly-usable module's exports reach user via the
            // same ImportAllExportsIntoUser path as a live consult.
            foreach (var od in entry.Operators)
            {
                bool exported = od.Type.EndsWith('*');
                string typeName = exported ? od.Type[..^1] : od.Type;
                var opType = typeName switch
                {
                    "fx" => Shumway.Compiler.Parsing.OperatorType.Fx,
                    "fy" => Shumway.Compiler.Parsing.OperatorType.Fy,
                    "xf" => Shumway.Compiler.Parsing.OperatorType.Xf,
                    "yf" => Shumway.Compiler.Parsing.OperatorType.Yf,
                    "xfx" => Shumway.Compiler.Parsing.OperatorType.Xfx,
                    "xfy" => Shumway.Compiler.Parsing.OperatorType.Xfy,
                    "yfx" => Shumway.Compiler.Parsing.OperatorType.Yfx,
                    _ => (Shumway.Compiler.Parsing.OperatorType?)null,
                } ;
                if (opType is not { } t) continue;
                // Bare-global text (no :- module/2) defined its ops in user
                // at consult time — replay matches; only an export-qualified
                // module's ops are scoped to its layer.
                var opTarget = entry.IsExportQualified
                    ? E.ModuleOperatorLayer(entry.ModuleName)
                    : E.Operators;
                opTarget.Define(od.Name, od.Priority, t);
                if (exported)
                {
                    if (!E._moduleExportedOps.TryGetValue(entry.ModuleName, out var xl))
                        E._moduleExportedOps[entry.ModuleName] = xl = new();
                    if (!xl.Contains((od.Priority, t, od.Name)))
                        xl.Add((od.Priority, t, od.Name));
                }
            }
            // The entry's CompiledBytecode + Defined metadata carry everything the
            // module needs: the bytecode is runtime-ready (mangled) and the Defined
            // list tells which functors are public / dynamic / local. Set up a
            // ModuleManifest from them and queue the precompiled predicates for the
            // static-link region; SetupQueryFromTerm plugs them in when it next
            // rebuilds the link.
            if (LoadsFromBytecode(entry))
            {
                // ADR-035 — under a debug session, debuggable code is shown from
                // the text it carries: materialise it for the debugger to open.
                // The baked stop sites reference "<module>.pl" (by base name),
                // and the materialised file has that base name, so interning its
                // full path upgrades the sites' file to an openable one.
                if (E._flags.DebugCodegen && !string.IsNullOrEmpty(entry.Source)
                    && EntryCarriesDebugWam(entry))
                {
                    string dbgFile = MaterialiseDebugSource(entry.ModuleName, entry.Source);
                    Shumway.Core.DebugSiteTable.InternFile(dbgFile);   // upgrade to an openable path
                    if (E.DebugSession is not null)
                        Debugging.ShumwayDebugHelper.NoteSourceFile(dbgFile);
                }
                // ADR-075: a module of a library being attached is declared,
                // and its code waits for the first call into it. One with
                // initialization goals comes in before its goals run
                // (decision 10), as a module a call brings in.
                if (E._attachingLibrary is not null && entry.ModuleName != Prelude.ModuleName)
                {
                    var declare = PrologEngine.ProfMark.Now();
                    E.NoteAttachedModule(entry, LoadEntryFromBytecode(entry, arityCode, deferCode: true));
                    declare.AddTo(ref PrologEngine.ProfAttachDeclareTicks, ref PrologEngine.ProfAttachDeclareBytes);
                }
                else
                    LoadEntryFromBytecode(entry, arityCode);
                continue;
            }

            // Consulted from its text: debuggable code outside a debug session,
            // or an entry with no code of its own, a bundle written from sources
            // (whose bytecode, if any, is a cache of that text, compiled without
            // the module's mangling and with no defined list). Under a debug
            // session its stop sites are stamped with a materialised copy of the
            // text, so a breakpoint resolves to the code the bundle holds, not to
            // a possibly different .pl on disk.
            string text = entry.Source;
            int prevDebugFile = E._debugFileId;
            try
            {
                if (E._flags.DebugCodegen && text.Length > 0)
                {
                    string materialised = MaterialiseDebugSource(entry.ModuleName, text);
                    E._debugFileId = Shumway.Core.DebugSiteTable.InternFile(materialised);
                    if (E.DebugSession is not null)
                        Debugging.ShumwayDebugHelper.NoteSourceFile(materialised);
                }
                // consult under the entry's module name so a
                // module-less file keeps the per-file module identity its
                // .shmo bytecode was compiled (and mangled) with, instead of
                // merging into the rolling "user" module.
                E.ConsultStringInner(text, recordInHistory: true,
                    moduleNameFallback: entry.ModuleName);
            }
            finally
            {
                E._debugFileId = prevDebugFile;
            }
        }

        // Bind persisted Tier-1 IL. RegisterBoundDelegate is first-wins, so this
        // must precede any IL warm — else warm compiles a region root
        // standalone and blocks the persisted delegate. An entry loaded from its
        // code warms inside LoadEntryFromBytecode (the entry loop above), which is
        // why that path binds its own persisted IL first (BindPersistedIlForEntry
        // at the top of LoadEntryFromBytecode); this loop is the idempotent
        // whole-bundle pass (cached, first-wins) that also covers the others,
        // whose warm runs in the loop below.
        foreach (var entry in effectiveEntries)
            if (!E.IsCodePending(entry.ModuleName)) BindPersistedIlForEntry(entry);

        // Decode the CompiledModule of each entry not loaded from it and feed IL warmup
        // (its PrecompiledClauseCache substitution remains active — made the
        // .shmo bytecode byte-identical to what SetupQueryFromTerm would
        // produce, so the warmed IL delegates' call sites resolve correctly).
        foreach (var entry in effectiveEntries)
        {
            if (entry.CompiledBytecode is null) continue;
            if (E.IsCodePending(entry.ModuleName)) continue;   // ADR-075: with its code
            // Those already decoded above (via LoadEntryFromBytecode).
            if (E._precompiledModules.ContainsKey(entry.ModuleName)
                && LoadsFromBytecode(entry)) continue;
            // Source-carrying: the source consult is the truth, so the bytecode is an
            // IL-warm / skip-compile cache only — don't register static predicates.
            // (The shared helper also remaps literals, which fixes float value-baking
            // for a warmed-from-bytecode source-carrying predicate under Threshold>0.)
            DecodeAndRegisterPrecompiledModule(entry, registerStaticPredicates: false);
        }
        // A bundle's predicates join the static program — drop the
        // ADR-015 cached static linked region so the next query rebuilds it.
        // An attach that only declared modules adds no static code: the goal
        // it runs in keeps the layout and adopts the dynamic predicates it
        // declared (ADR-075), or lays the program out again
        // (PrologEngine.LoadBundleLinkingLive).
        if (E._attachingLibrary is not null && E._liveConsultEngine is not null
            && bundle.WasmModules.Count == 0 && OnlyDeclared(effectiveEntries))
            E._attachDeclaredOnly = true;
        else
        {
            E._staticLink = null;
            E.InvalidatePersistent();
        }
        // The bundle's wasm modules wait for that link: a wasm tier installs
        // them when the next query setup links (or on its own tick). Queued
        // whether or not a tier is attached yet -- the web boot attaches its
        // tier after loading the stdlib bundle. An attached library's wait for
        // its modules (ADR-075).
        if (E._attachingLibrary is { } attaching)
            E.QueueLibraryWasm(attaching, bundle.WasmModules);
        else
            foreach (var module in bundle.WasmModules)
                E.IlPromotion.PendingWasmModules.Add(module);
        LastLoadedModules = effectiveEntries
            .Select(e => string.IsNullOrEmpty(e.ModuleName) ? PrologEngine.DefaultModuleName : e.ModuleName)
            .Distinct().ToList();
        foreach (string module in LastLoadedModules)
            if (module != PrologEngine.DefaultModuleName) E._modulesFromBundles.Add(module);
        E.KeepProgramNamesFromArityLibrary();
        // Before the live link and the initialization goals, which resolve
        // through the bare aliases this gives (ADR-056, amendment).
        if (E._libraryBundleLoadDepth > 0)
            foreach (string module in LastLoadedModules)
                if (module != PrologEngine.DefaultModuleName
                    && E._modules.TryGetValue(module, out var loadedManifest)
                    && !loadedManifest.IsExportQualified
                    && !E._bareLibraryModules.Contains(module))
                    E._bareLibraryModules.Add(module);

        // The set_prolog_flag/2 calls the modules' loads made, in entry order.
        // Nothing loaded above reads them: an entry loaded from its code is
        // not read, and one consulted from its text made its own calls.
        foreach (var entry in effectiveEntries)
            foreach (var fs in entry.Flags) E.ApplyBundleFlag(fs);

        // restore/0 with no save/0 goes back to this (Arity/Prolog32).
        if (bundle.ArityCompat) E.NoteInitialDb();

        // The initialization/1 goals of the modules compiled from the file
        // alone, once the whole program is in (ISO 7.4.2.8), each in its
        // module. One that fails or raises is reported and the next runs;
        // halt ends the load.
        var later = deferredInitialization ?? E._deferredBundleInitialization;
        foreach (var entry in effectiveEntries)
            foreach (var goal in entry.InitializationGoals)
                if (later is not null) later.Add((goal, entry.ModuleName));
                else E.RunInitializationGoal(goal, entry.ModuleName);

        // Cross-process functor-id drift diagnostic (see PersistedIlBuilder).
        var dumpFidsEnv = System.Environment.GetEnvironmentVariable("SHUMWAY_PERSIST_DUMP_FIDS");
        if (!string.IsNullOrEmpty(dumpFidsEnv))
        {
            foreach (var ind in dumpFidsEnv.Split(','))
            {
                var slash = ind.IndexOf('/');
                if (slash < 0) continue;
                if (!int.TryParse(ind.AsSpan(slash + 1), out int ar)) continue;
                string nm = ind.Substring(0, slash);
                int aid = Shumway.Core.AtomTable.Intern(nm).Id;
                int fid = Shumway.Core.FunctorTable.Intern(aid, ar);
                System.Console.Error.WriteLine($"[load-fid] {nm}/{ar} atom={aid} functor={fid}");
            }
        }
    }

    /// <summary>overwrites every build-time atom-id / functor-id
    /// / resume-marker constant in <paramref name="ilBytes"/> with the
    /// runtime-process equivalent, in-place. The patch sites carry the
    /// build-process <c>(name, arity)</c> pair plus a recorded absolute
    /// byte offset; for each, we intern the name in the current process,
    /// compute the runtime id (or recompute the resume marker via
    /// <see cref="Shumway.Core.Activation.EncodeResumeMarker"/>), and write
    /// the four little-endian bytes back into <paramref name="ilBytes"/>
    /// at that offset. Runs before <c>Assembly.Load</c> so the JIT sees
    /// runtime values as inline IL constants — zero per-dispatch
    /// overhead.</summary>
    /// <summary>Stage B.1 — populate the interpreter's
    /// IlByFunctorId table from <see cref="E.IlPromotion"/>, then rewrite
    /// every <see cref="Shumway.Core.Opcode.Call"/> site whose callee
    /// already has a registered IL delegate into the equivalent
    /// <see cref="Shumway.Core.Opcode.CallIl"/>. The two opcodes share
    /// width (9 bytes) and operand layout — the only difference is the
    /// opcode byte and the meaning of the 4-byte target operand
    /// (address → functor id) — so the rewrite is in-place. Idempotent
    /// (skips sites whose opcode is no longer <c>Call</c>, e.g. when
    /// a re-link revisits a previously-rewritten persistent buffer).</summary>
    private int _diagCallIlCount;

    /// <summary>ADR-061: every promoted predicate's continuation methods, into
    /// this query's activation.</summary>
    private void InstallCpsTables(Shumway.Interpreter.BytecodeInterpreter interp)
    {
        foreach (var (fid, cps) in E.IlPromotion.CpsEntries())
            interp.Activation.InstallCps(fid, cps.Entry, cps.Resumes, cps.AltEntry);
    }
    // What a walk of the persistent buffer's call sites left, for the setups
    // after it: the fid-keyed predicate view, the table of compiled code a
    // query starts with, and the record of the sites still generic
    // (_promotableCallSites). Kept as the walk would build it by whatever
    // changes it: a load (LinkCallSitesOf, ForgetCallSitesOf), compiled code
    // that comes or goes and a predicate refused for good (OnCalleeChanged), a
    // linked site that went back to a plain call (OnIlSiteHealed). A setup
    // then classifies only the query's own predicates. Walked again when the
    // buffer is another, the program stamp moved, or the call sites of the
    // whole program are to be linked again (IlPromotionStore.RelinkStamp).
    private sealed class CallSiteRewriteCache
    {
        public required byte[]? PersistentRef;
        public required int RelinkStamp;
        public required int ProgramStamp;
        public required Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate> PredicateByFid;
        // Never handed to an interpreter: each one runs on a copy, whose
        // slots a mutation clears.
        public Func<Shumway.Core.Activation, int, bool>?[]? IlTableTemplate;
    }
    private CallSiteRewriteCache? _callSiteCache;

    /// <summary>The code of <paramref name="pred"/> at <paramref name="addr"/>
    /// is no longer what a call of it runs (a load replaced it, withdrew it or
    /// turned it dynamic): the call sites recorded in it by position go, since
    /// its bytes hold a jump or other code from here on (ADR-015, clause
    /// selection amendment).</summary>
    internal void ForgetCallSitesOf(Shumway.Compiler.Wam.CompiledPredicate pred, int addr)
    {
        foreach (var site in pred.CallSites)
        {
            if (!_promotableCallSites.TryGetValue(site.CalleeFunctorId, out var list)) continue;
            int at = addr + site.OpcodeOffset;
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i].AbsAddr == at)
                {
                    list.RemoveAt(i);
                    break;
                }
        }
    }

    /// <summary>Code a load linked into the host's buffer: its call sites are
    /// classified as a setup's walk classifies them, so the record is the one
    /// a walk of the whole program builds and the next setup has none to do.</summary>
    internal void LinkCallSitesOf(Shumway.Core.Activation engine,
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> linked)
    {
        if (_callSiteCache is not { } cache) return;
        foreach (var (_, pred) in linked) cache.PredicateByFid[pred.FunctorId] = pred;
        Func<Shumway.Core.Activation, int, bool>?[]? ilTable = null;
        for (int i = E._liveInterps.Count - 1; i >= 0; i--)
            if (E._liveInterps[i].TryGetTarget(out var live) && ReferenceEquals(live.Activation, engine))
            {
                ilTable = live.IlByFunctorId;
                break;
            }
        RewriteCallSites(linked, ilTable, cache.PredicateByFid, 0, 0);
    }

    /// <summary>The recorded call sites, in order. For tests.</summary>
    internal List<(int Callee, int At, bool IsExecute)> RecordedCallSites()
    {
        var all = new List<(int Callee, int At, bool IsExecute)>();
        foreach (var (callee, sites) in _promotableCallSites)
            foreach (var (at, isExecute) in sites) all.Add((callee, at, isExecute));
        all.Sort();
        return all;
    }

    /// <summary>The table of compiled code a query starts with, by functor:
    /// the method each entry runs, and the delegate it runs it on when it is
    /// the predicate's own. For tests.</summary>
    internal List<(int Fid, System.Reflection.MethodInfo Runs, Delegate? Code)> CompiledCodeSlots()
    {
        var slots = new List<(int, System.Reflection.MethodInfo, Delegate?)>();
        if (_callSiteCache?.IlTableTemplate is { } tpl)
            for (int fid = 0; fid < tpl.Length; fid++)
                if (tpl[fid] is { } entry) slots.Add((fid, entry.Method, entry.Target as Delegate));
        return slots;
    }

    /// <summary>The host's buffer grew into a new array with the same code at
    /// the same places: what was recorded by position holds for it.</summary>
    internal void CallSitesMoved(byte[] from, byte[] to)
    {
        if (_callSiteCache is { } cache && ReferenceEquals(cache.PersistentRef, from))
            cache.PersistentRef = to;
    }

    internal void InstallCallIlRewrites(
        Shumway.Interpreter.BytecodeInterpreter interp,
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> predicatesByAddress,
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> queryPredicatesByAddress,
        int queryStart, int queryEnd)
    {
        _diagCallIlCount = 0;
        _rewriteInterp = interp;
        // ADR-034 cross-activation variant: mutation-time IlByFunctorId slot
        // clearing must reach every live interpreter, not just the current one
        // (a suspended outer activation's table otherwise keeps dispatching an
        // evicted dynamic snapshot — the Logtalk-under-promotion silent
        // failure: '$lgt_current_object_'/11 served pre-assert answers).
        for (int i = E._liveInterps.Count - 1; i >= 0; i--)
            if (!E._liveInterps[i].TryGetTarget(out _)) E._liveInterps.RemoveAt(i);
        E._liveInterps.Add(new WeakReference<Shumway.Interpreter.BytecodeInterpreter>(interp));
        E.IlPromotion.CalleeChanged = _onCalleeChanged ??= OnCalleeChanged;
        interp.IlSiteHealed = _onIlSiteHealed ??= OnIlSiteHealed;

        var cache = _callSiteCache;
        bool warm = cache is not null
            && ReferenceEquals(cache.PersistentRef, E._persistentProgram)
            && cache.RelinkStamp == E.IlPromotion.RelinkStamp
            && cache.ProgramStamp == E._programStamp;

        // Under a tracer the query starts with no compiled code to call: a
        // linked site misses the table and goes back to a plain call.
        bool interpreted = E.IlPromotion.CallsStayInterpreted;
        Func<Shumway.Core.Activation, int, bool>?[]? ilTable;
        Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate> predicateByFid;
        if (warm)
        {
            var tpl = cache!.IlTableTemplate;
            ilTable = tpl is null || interpreted
                ? null : (Func<Shumway.Core.Activation, int, bool>?[])tpl.Clone();
            predicateByFid = cache.PredicateByFid;
            interp.IlByFunctorId = ilTable;
            if (!interpreted) InstallCpsTables(interp);
            DiagIlTable(ilTable);
            // Only the query's predicates need their sites classified: the
            // rest of the buffer's are as a walk would leave them.
            RewriteCallSites(queryPredicatesByAddress, ilTable, predicateByFid, queryStart, queryEnd);
            DiagIlRewriteTotal();
            return;
        }

        E.CallSiteWalks++;
        _promotableCallSites.Clear();
        // Snapshot every currently-promoted IL delegate, indexed by
        // functor id. The PredicateDelegate -> Func<Activation,int,bool>
        // bridge allocates one wrapper per IL predicate, here at link
        // time — not per dispatch.
        int maxFid = -1;
        foreach (int fid in E.IlPromotion.PromotedFunctorIds())
            if (fid > maxFid) maxFid = fid;
        ilTable = null;
        if (maxFid >= 0)
        {
            ilTable = new Func<Shumway.Core.Activation, int, bool>?[maxFid + 1];
            foreach (int fid in E.IlPromotion.PromotedFunctorIds())
            {
                var del = E.IlPromotion.TryGet(fid);
                if (del is null) continue;
                // Method-group conversion: del.Invoke creates a
                // Func<Activation,int,bool> that calls through to del.
                ilTable[fid] = E.IlPromotion.TableEntry(fid, del);
            }
        }
        // The interp gets its own copy; the pristine array is the template.
        interp.IlByFunctorId = ilTable is null || interpreted
            ? null : (Func<Shumway.Core.Activation, int, bool>?[])ilTable.Clone();
        if (!interpreted) InstallCpsTables(interp);
        DiagIlTable(interp.IlByFunctorId);

        // Stage B.2 — build a fid-keyed view of
        // predicatesByAddress so we can look up the callee's
        // CompiledPredicate by functor id when classifying Call sites
        // as bytecode-only. The same predicate may live under
        // multiple addresses (the enter_dynamic trampoline
        // is at the entry address but the chain bodies sit at later
        // addresses); the functor id is unique.
        predicateByFid = new Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate>(
            predicatesByAddress.Count);
        foreach (var (_, p) in predicatesByAddress)
            predicateByFid[p.FunctorId] = p;

        RewriteCallSites(predicatesByAddress, interp.IlByFunctorId, predicateByFid, queryStart, queryEnd);
        _callSiteCache = new CallSiteRewriteCache
        {
            PersistentRef = E._persistentProgram,
            RelinkStamp = E.IlPromotion.RelinkStamp,
            ProgramStamp = E._programStamp,
            PredicateByFid = predicateByFid,
            IlTableTemplate = ilTable,
        };
        DiagIlRewriteTotal();
    }

    private void RewriteCallSites(
        IReadOnlyDictionary<int, Shumway.Compiler.Wam.CompiledPredicate> predicatesByAddress,
        Func<Shumway.Core.Activation, int, bool>?[]? ilTable,
        Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate> predicateByFid,
        int queryStart, int queryEnd)
    {
        // A reloaded predicate's entry is `execute <its version>`, listed under
        // the version's predicate: the offsets of its call sites are the
        // version's, and at the entry they name bytes of other code.
        var stable = E.DynChains.StableEntries;
        byte[] buf = E._persistentProgram!;
        foreach (var (predAddr, pred) in predicatesByAddress)
        {
            if (stable is not null && stable.TryGetValue(pred.FunctorId, out int stub) && stub == predAddr)
                continue;
            foreach (var site in pred.CallSites)
            {
                int calleeFid = site.CalleeFunctorId;
                int absAddr = predAddr + site.OpcodeOffset;
                bool hasIl = ilTable is not null
                    && (uint)calleeFid < (uint)ilTable.Length
                    && ilTable[calleeFid] is not null;
                // Not the query's own code: it goes with the query.
                if (ClassifySite(buf, absAddr, site.IsExecute, calleeFid, hasIl, predicateByFid)
                    && (absAddr < queryStart || absAddr >= queryEnd))
                    RecordSite(calleeFid, absAddr, site.IsExecute);
            }
        }
    }

    /// <summary>Decides one generic Call/Execute site of the persistent
    /// buffer, which keeps its width and its operand's place:
    /// <list type="bullet">
    /// <item>CallIl/ExecuteIl when the callee has compiled code
    /// (<paramref name="hasIl"/>): the operand becomes its functor id.</item>
    /// <item>CallBytecode/ExecuteBytecode when it never will: the operand
    /// stays the address.</item>
    /// <item>Left generic when the callee may be compiled later, is not
    /// linked yet, or is dynamic.</item>
    /// </list>
    /// True for a site left generic that is to be recorded, so that it is
    /// decided again when its callee changes. A site that is no longer the
    /// plain opcode was decided before, or its bytes are other code now.</summary>
    private bool ClassifySite(byte[] buf, int absAddr, bool isExecute, int calleeFid, bool hasIl,
        Dictionary<int, Shumway.Compiler.Wam.CompiledPredicate> predicateByFid)
    {
        int width = isExecute ? 5 : 9;
        if (absAddr < 0 || absAddr + width > buf.Length) return false;
        byte expected = isExecute
            ? (byte)Shumway.Core.Opcode.Execute
            : (byte)Shumway.Core.Opcode.Call;
        if (buf[absAddr] != expected) return false;

        // ADR-023/034: never for a dynamic callee. Its snapshot goes at the
        // first assert or retract while the linked site stays in the buffer,
        // and the generic path resolves per call and sees the eviction.
        if (hasIl && !E._dynStore.IsDynamic(calleeFid))
        {
            DiagCountCallIlRewrite();
            buf[absAddr] = isExecute
                ? (byte)Shumway.Core.Opcode.ExecuteIl
                : (byte)Shumway.Core.Opcode.CallIl;
            Shumway.Core.BytecodeIO.WriteInt32(buf, absAddr + 1, calleeFid);
            return false;
        }

        // A dynamic predicate keeps the generic path either way: its
        // dispatch feeds the counter that drives re-indexing.
        predicateByFid.TryGetValue(calleeFid, out var calleePred);
        if (calleePred is not null && IsDynamicPredicate(calleePred)) return false;
        if (calleePred is not null && E.IlPromotion.IsPermanentlyBytecodeOnly(calleeFid, calleePred))
        {
            buf[absAddr] = isExecute
                ? (byte)Shumway.Core.Opcode.ExecuteBytecode
                : (byte)Shumway.Core.Opcode.CallBytecode;
            return false;
        }
        return true;
    }

    private void RecordSite(int calleeFid, int absAddr, bool isExecute)
    {
        if (!_promotableCallSites.TryGetValue(calleeFid, out var list))
            _promotableCallSites[calleeFid] = list = new();
        list.Add((absAddr, isExecute));
    }

    // Generic Call/Execute sites of the persistent buffer whose callee may be
    // compiled later, by callee. Built by a walk of the program
    // (InstallCallIlRewrites) and kept as that walk would build it
    // (CallSiteRewriteCache).
    private readonly Dictionary<int, List<(int AbsAddr, bool IsExecute)>> _promotableCallSites = new();
    private Shumway.Interpreter.BytecodeInterpreter? _rewriteInterp;
    private Action<int>? _onCalleeChanged;
    private Action<Shumway.Interpreter.BytecodeInterpreter, byte[], int, int, bool>? _onIlSiteHealed;

    /// <summary>What a call of <paramref name="calleeFid"/> runs changed
    /// (<see cref="IlPromotionStore.CalleeChanged"/>, on the engine thread).
    /// The running query's table takes compiled code that came, the table the
    /// next queries start with takes it or lets go of it, and the callee's
    /// recorded sites are decided again: linked to the compiled code, or made
    /// bytecode-only once it is refused for good. The setup after it finds
    /// what a walk of the program would leave (ADR-011, clause selection
    /// amendment).</summary>
    private void OnCalleeChanged(int calleeFid)
    {
        var del = E.IlPromotion.TryGet(calleeFid);
        var entry = del is null ? null : E.IlPromotion.TableEntry(calleeFid, del);
        // A tracer keeps calls on the interpreter: the running table stays
        // empty and the sites plain.
        bool runs = entry is not null && !E.IlPromotion.CallsStayInterpreted;
        if (entry is not null && runs && _rewriteInterp is { } interp)
        {
            interp.IlByFunctorId = WithSlot(interp.IlByFunctorId, calleeFid, entry);
            if (E.IlPromotion.TryGetCps(calleeFid) is { } cps)   // ADR-061
                interp.Activation.InstallCps(calleeFid, cps.Entry, cps.Resumes, cps.AltEntry);
        }
        // Code that went left the live tables already (ClearLiveIlSlots).
        var buf = E._persistentProgram;
        if (_callSiteCache is not { } cache || buf is null || !ReferenceEquals(cache.PersistentRef, buf))
            return;
        if (entry is not null) cache.IlTableTemplate = WithSlot(cache.IlTableTemplate, calleeFid, entry);
        else if (cache.IlTableTemplate is { } tpl && (uint)calleeFid < (uint)tpl.Length) tpl[calleeFid] = null;

        if (!_promotableCallSites.TryGetValue(calleeFid, out var sites)) return;
        int kept = 0;
        for (int i = 0; i < sites.Count; i++)
        {
            var (absAddr, isExecute) = sites[i];
            if (ClassifySite(buf, absAddr, isExecute, calleeFid, runs, cache.PredicateByFid))
                sites[kept++] = sites[i];
        }
        sites.RemoveRange(kept, sites.Count - kept);
    }

    private static Func<Shumway.Core.Activation, int, bool>?[] WithSlot(
        Func<Shumway.Core.Activation, int, bool>?[]? table, int fid, Func<Shumway.Core.Activation, int, bool> entry)
    {
        if (table is null || fid >= table.Length)
        {
            // By half: a bundle bound in a goal installs thousands, one by one.
            var grown = new Func<Shumway.Core.Activation, int, bool>?[
                Math.Max(fid + 1, table is null ? 0 : table.Length + table.Length / 2)];
            table?.CopyTo(grown, 0);
            table = grown;
        }
        table[fid] = entry;
        return table;
    }

    /// <summary>A linked site of <paramref name="buf"/> went back to a plain
    /// call, its callee's compiled code gone or kept from this query
    /// (<see cref="Shumway.Interpreter.BytecodeInterpreter.IlSiteHealed"/>): it
    /// is recorded again, as a walk finds it. Never linked from here, which
    /// would send the same call back to the site it just left.</summary>
    private void OnIlSiteHealed(Shumway.Interpreter.BytecodeInterpreter interp, byte[] buf, int pc,
        int calleeFid, bool isExecute)
    {
        if (_callSiteCache is not { } cache || !ReferenceEquals(cache.PersistentRef, buf)
            || PrologEngine.InQueryCode(interp.Activation, pc))
            return;
        if (ClassifySite(buf, pc, isExecute, calleeFid, hasIl: false, cache.PredicateByFid))
            RecordSite(calleeFid, pc, isExecute);
    }

    /// <summary>diag-build-only (<c>-p:ShumwayDiag=true</c> +
    /// <c>SHUMWAY_IL_DIAG=1</c>): the per-query IL-dispatch
    /// diagnostics. All three hooks are stripped from normal builds.</summary>
    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private void DiagIlTable(Func<Shumway.Core.Activation, int, bool>?[]? ilTable)
    {
        if (System.Environment.GetEnvironmentVariable("SHUMWAY_IL_DIAG") == "1")
            System.Console.Error.WriteLine(
                $"[il-diag] promoted/registered fids={E.IlPromotion.PromotedFunctorIds().Count()} "
                + $"ilTable.Length={(ilTable?.Length ?? 0)} Threshold={E.IlPromotion.Threshold}");
    }

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private void DiagCountCallIlRewrite() => _diagCallIlCount++;

    [System.Diagnostics.Conditional("SHUMWAY_DIAG")]
    private void DiagIlRewriteTotal()
    {
        if (System.Environment.GetEnvironmentVariable("SHUMWAY_IL_DIAG") == "1")
            System.Console.Error.WriteLine(
                $"[il-diag] CallIl/ExecuteIl rewrites installed this query={_diagCallIlCount}");
    }

    /// <summary>True when the predicate is a dynamic
    /// one (its bytecode begins with <see cref="Shumway.Core.Opcode.EnterDynamic"/>
    ///). Dynamic predicates must keep using the
    /// <see cref="Shumway.Core.Opcode.Call"/> / <see cref="Shumway.Core.Opcode.Execute"/>
    /// path, which is where their chain is entered.</summary>
    private static bool IsDynamicPredicate(Shumway.Compiler.Wam.CompiledPredicate pred)
        => pred.Bytecode.Length > 0
            && pred.Bytecode[0] == (byte)Shumway.Core.Opcode.EnterDynamic;

    // ---- process-wide persisted-IL cache ---------------------
    // Loading a bundle entry's persisted IL means: clone + patch the assembly
    // image, Assembly.Load, reflect the P_* methods, CreateDelegate each. All
    // of that output is engine-agnostic — compiled IL takes Activation as a
    // parameter (the ADR-011 invariant), functor ids come from the process-
    // global atom/functor tables, and resume markers are process-global dense
    // ids — and the patch application itself is deterministic within a process
    // (each sentinel resolves by name through the global tables). So the load
    // is done once per IL content for the process lifetime and shared across
    // engines, mirroring the _loadedNativeLibraries table. Without this, an
    // EnginePool loading the same bundle N times paid N Assembly.Loads and N
    // JITs of identical code. Entries never evict — like a loaded native
    // library, a loaded assembly can't be unloaded anyway (no collectible
    // AssemblyLoadContext here by design: the delegates are cached globally).
    private sealed class PersistedIlModule
    {
        public required List<(int Slot, int FunctorId, Shumway.Compiler.Il.PredicateDelegate Delegate,
            bool Wakes)> Bound;
        public Dictionary<int, byte[]>? IndexGraphs;   // runtime fid → dispatch graph
        public Dictionary<int, int>? RegionAliases;    // member fid → resume marker
        // A predicate in several methods: its parts. Its delegate is the head.
        public Dictionary<int, Shumway.Compiler.Il.PredicateDelegate[]>? Parts;

        private Dictionary<int, Shumway.Compiler.Il.PredicateDelegate>? _byFunctor;

        public Shumway.Compiler.Il.PredicateDelegate? DelegateOf(int functorId)
        {
            if (_byFunctor is null)
            {
                var map = new Dictionary<int, Shumway.Compiler.Il.PredicateDelegate>(Bound.Count);
                foreach (var (_, fid, del, _) in Bound) map[fid] = del;
                _byFunctor = map;
            }
            return _byFunctor.TryGetValue(functorId, out var d) ? d : null;
        }

        // ADR-061: where each predicate's continuation methods are in Type.
        // Bound and compiled when the predicate is hot, once per process.
        public required Type Type;
        public Dictionary<int, Shumway.Compiler.Il.IlPredicateCompiler.CpsLayout>? CpsLayouts;
        private readonly Dictionary<int, Shumway.Compiler.Il.IlPredicateCompiler.CpsCode> _cps = new();

        /// <summary>The predicate's continuation methods, compiled on the
        /// caller's thread (the compile worker's).</summary>
        public Shumway.Compiler.Il.IlPredicateCompiler.CpsCode BindCps(int functorId)
        {
            lock (_cps)
            {
                if (!_cps.TryGetValue(functorId, out var code))
                    _cps[functorId] = code = Shumway.Compiler.Il.IlPredicateCompiler.BindCps(
                        Type, CpsLayouts![functorId], functorId);
                return code;
            }
        }
    }

    /// <summary>What an entry's compiled code holds, by predicate, read from its
    /// table: the image is not touched. Functor ids are this process's.</summary>
    private sealed class PersistedIlIndex
    {
        public required List<(int FunctorId, bool Wakes, bool HasCps, int Cost, int Tries, int SnapshotClauses,
            int[]? SnapshotAlternatives)> Predicates;
        public Dictionary<int, byte[]>? IndexGraphs;   // runtime fid → dispatch graph
        public Dictionary<int, int>? RegionAliases;    // member fid → resume marker
    }

    // By the table's own bytes: engines that load one bundle share the index.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], PersistedIlIndex>
        _persistedIndexes = new();

    private static PersistedIlIndex ReadPersistedIndex(byte[] table, byte[]? patches) =>
        _persistedIndexes.GetValue(table, bytes =>
        {
            // Before the member aliases intern a marker of a region alone.
            ReserveMarkerRuns(patches);
            var index = new PersistedIlIndex { Predicates = new() };
            foreach (var pe in Shumway.Compiler.Il.IlPersistedEntryCodec.Decode(bytes))
            {
                int fid = Shumway.Core.FunctorTable.Intern(Shumway.Core.AtomTable.Intern(pe.Name, permanent: true).Id, pe.Arity);
                index.Predicates.Add((fid, pe.Wakes, pe.Cps is not null, pe.Cost, pe.Tries, pe.SnapshotClauses,
                    pe.SnapshotAlternatives));
                if (pe.IndexGraph is { Length: > 0 } graph)
                    (index.IndexGraphs ??= new())[fid] = graph;
                if (pe.RegionMembers is { Count: > 0 } members)
                    foreach (var (name, arity, cursor) in members)
                    {
                        int member = Shumway.Core.FunctorTable.Intern(
                            Shumway.Core.AtomTable.Intern(name, permanent: true).Id, arity);
                        (index.RegionAliases ??= new())[member] = Activation.EncodeResumeMarker(fid, cursor);
                    }
            }
            return index;
        });

    private static readonly Dictionary<string, PersistedIlModule?> _loadedPersistedIl = new();
    private static readonly object _loadedPersistedIlLock = new();

    /// <summary>Test/diagnostic: the number of real <c>Assembly.Load</c> calls
    /// for persisted IL (distinct content loads once for the whole process).</summary>
    internal static int PersistedIlLoadCount;

    /// <summary>Test/diagnostic: whether this entry's persisted IL is already
    /// in the process-wide cache (a later LoadBundle of the same content
    /// reuses the loaded assembly + delegates instead of re-loading).</summary>
    internal static bool IsPersistedIlCached(BundleEntry entry)
    {
        lock (_loadedPersistedIlLock)
            return _loadedPersistedIl.ContainsKey(PersistedIlCacheKey(entry));
    }

    /// <summary>Content key over everything that determines the loaded module:
    /// the IL image plus its patch and entries tables. Same bytes ⇒ same
    /// patched assembly within this process (patches resolve by name against
    /// the global tables), so a hash of the inputs is a sound identity.</summary>
    private static string PersistedIlCacheKey(BundleEntry entry)
    {
        using var sha = new ContentHash();
        var len = new byte[4];
        void Add(byte[]? b)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(len, b?.Length ?? -1);
            sha.AppendData(len);
            if (b is not null) sha.AppendData(b);
        }
        Add(entry.CompiledIl);
        Add(entry.CompiledIlPatches);
        Add(entry.CompiledIlEntries);
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static PersistedIlModule? GetOrLoadPersistedIl(BundleEntry entry)
    {
        string key = PersistedIlCacheKey(entry);
        // The lock is held across Assembly.Load on purpose (same discipline as
        // UseNativeLibrary): the guarantee is load-ONCE, and a racing second
        // loader would otherwise produce a duplicate assembly + JIT.
        lock (_loadedPersistedIlLock)
        {
            if (_loadedPersistedIl.TryGetValue(key, out var cached)) return cached;
            var module = LoadPersistedIl(entry);
            _loadedPersistedIl[key] = module;
            return module;
        }
    }

    /// <summary>SHUMWAY_BUNDLE_DIAG=1 — cross-process bundle forensics: a child
    /// prints what it actually loaded (hashes of the blobs, patch counts) to
    /// stderr, so a failing spawner's captured transcript can be lined up
    /// against the same hashes computed on the bytes it wrote. Matching hashes
    /// clear the file transfer and indict patch/execution in the child.</summary>
    private static readonly bool BundleDiag =
        Environment.GetEnvironmentVariable("SHUMWAY_BUNDLE_DIAG") == "1";

    internal static string DiagHash(byte[]? bytes) => bytes is null ? "null"
        : Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(bytes)).Substring(0, 8);

#if !NETFRAMEWORK
    /// <summary>Loads persisted IL so that its references to the engine bind.
    /// <c>Assembly.Load(byte[])</c> gives the assembly a context of its own
    /// whose references resolve in the default context; a host that loaded
    /// the engine into a context of its own (a plugin, two builds side by
    /// side) has no <c>Shumway.Core</c> there, and the first delegate fails
    /// to bind. The context here resolves them where <c>Shumway.Embedding</c>
    /// lives, and is the default probe when that is the default context. Not
    /// collectible, like the delegates cached from it.</summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Persisted IL is bound only where RuntimeCaps.SupportsRuntimeCodegen holds (BindPersistedIlForEntry), never under Native AOT; the types it reflects on are that IL's.")]
    private static System.Reflection.Assembly LoadWhereTheEngineResolves(byte[] ilBytes)
    {
        var engine = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(BundleLoader).Assembly)
            ?? System.Runtime.Loader.AssemblyLoadContext.Default;
        return new PersistedIlLoadContext(engine)
            .LoadFromStream(new System.IO.MemoryStream(ilBytes, writable: false));
    }

    private sealed class PersistedIlLoadContext : System.Runtime.Loader.AssemblyLoadContext
    {
        private readonly System.Runtime.Loader.AssemblyLoadContext _engine;

        public PersistedIlLoadContext(System.Runtime.Loader.AssemblyLoadContext engine)
            : base("Shumway persisted IL") => _engine = engine;

        protected override System.Reflection.Assembly? Load(System.Reflection.AssemblyName name)
        {
            if (ReferenceEquals(_engine, Default)) return null;
            foreach (var loaded in _engine.Assemblies)
                if (string.Equals(loaded.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            try { return _engine.LoadFromAssemblyName(name); }
            catch (System.IO.FileNotFoundException) { return null; }
        }
    }
#endif

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Persisted IL is bound only where RuntimeCaps.SupportsRuntimeCodegen holds (BindPersistedIlForEntry), never under Native AOT; the types it reflects on are that IL's.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Persisted IL is bound only where RuntimeCaps.SupportsRuntimeCodegen holds (BindPersistedIlForEntry), never under Native AOT; the types it reflects on are that IL's.")]
    private static PersistedIlModule? LoadPersistedIl(BundleEntry entry)
    {
        // overwrite each baked build-time atom/functor/builtin id sentinel
        // with the runtime-process id before handing the bytes to
        // Assembly.Load. Once the assembly is loaded its IL is read-only
        // mapped, so the patch must happen on the byte buffer (a copy so we
        // don't mutate the caller's reusable BundleEntry).
        byte[] ilBytes = entry.CompiledIl!;
        int patchCount = 0;
        if (entry.CompiledIlPatches is not null && entry.CompiledIlPatches.Length > 0)
        {
            ilBytes = (byte[])entry.CompiledIl!.Clone();
            patchCount = Shumway.Compiler.Il.IlPatchSiteCodec
                .Decode(entry.CompiledIlPatches).Count;
            ApplyIlPatches(ilBytes, entry.CompiledIlPatches);
        }
        if (BundleDiag)
        {
            Console.Error.WriteLine(
                $"[bundle-diag-child] {entry.ModuleName}: "
                + $"il-pre={DiagHash(entry.CompiledIl)}/{entry.CompiledIl!.Length}B "
                + $"patches={patchCount}({DiagHash(entry.CompiledIlPatches)}) "
                + $"il-post={DiagHash(ilBytes)} "
                + $"bytecode={DiagHash(entry.CompiledBytecode)} "
                + $"ilEntries={DiagHash(entry.CompiledIlEntries)} "
                + $"{IlCompileWorker.Describe()}");
            // Re-verify every patch site against a fresh intern of its name:
            // a mismatch here means the id the patch wrote and the id the
            // table answers now disagree — the torn-intern signature the
            // cross-process flake evidence points at (bytes verified good,
            // values wrong at runtime).
            if (entry.CompiledIlPatches is { Length: > 0 })
                VerifyIlPatches(ilBytes, entry.CompiledIlPatches, entry.ModuleName);
        }
#if NETFRAMEWORK
        var asm = System.Reflection.Assembly.Load(ilBytes);
#else
        var asm = LoadWhereTheEngineResolves(ilBytes);
#endif
        System.Threading.Interlocked.Increment(ref PersistedIlLoadCount);
        var type = asm.GetType(Shumway.Compiler.Il.PersistedIlBuilder.TypeName);
        if (type is null) return null;

        // Method-name layout from PersistedIlBuilder:
        //   P_{slot}_{functorId}_{sanitisedName}
        // or, for a predicate with continuation methods, its cold method's
        // name (ADR-061), which only the table gives.
        // when CompiledIlEntries is present (V3+ bundles), use the
        // per-method (name, arity) table to intern the name in this process
        // and bind the delegate under the runtime functor id. Falls back to
        // parsing the build-time functor id from the method name only for
        // pre-V3 bundles (which never run cross-process correctly anyway).
        Dictionary<string, (string Name, int Arity, int Slot)>? methodInfo = null;
        Dictionary<string, byte[]>? graphByMethod = null;
        Dictionary<string, IReadOnlyList<(string Name, int Arity, int Cursor)>>?
            regionMembersByMethod = null;
        Dictionary<string, Shumway.Compiler.Il.IlPredicateCompiler.CpsLayout>? cpsByMethod = null;
        HashSet<string>? wakingMethods = null;
        Dictionary<string, Shumway.Compiler.Il.IlPersistedParts>? partsByMethod = null;
        if (entry.CompiledIlEntries is not null && entry.CompiledIlEntries.Length > 0)
        {
            methodInfo = new Dictionary<string, (string, int, int)>();
            foreach (var pe in Shumway.Compiler.Il.IlPersistedEntryCodec.Decode(
                entry.CompiledIlEntries))
            {
                methodInfo[pe.MethodName] = (pe.Name, pe.Arity, pe.Slot);
                if (pe.IndexGraph is { Length: > 0 } g)
                    (graphByMethod ??= new Dictionary<string, byte[]>())[pe.MethodName] = g;
                if (pe.RegionMembers is { Count: > 0 } rm)
                    (regionMembersByMethod ??= new())[pe.MethodName] = rm;
                if (pe.Cps is { } layout) (cpsByMethod ??= new())[pe.MethodName] = layout;
                if (pe.Wakes) (wakingMethods ??= new()).Add(pe.MethodName);
                if (pe.Parts is { } inParts) (partsByMethod ??= new())[pe.MethodName] = inParts;
            }
        }
        Dictionary<int, Shumway.Compiler.Il.PredicateDelegate[]>? partsByFunctor = null;
        var partSlots = new List<(int Slot, Shumway.Compiler.Il.PredicateDelegate Delegate)>();
        var bound = new List<(int Slot, int FunctorId, Shumway.Compiler.Il.PredicateDelegate Delegate,
            bool Wakes)>();
        Dictionary<int, Shumway.Compiler.Il.IlPredicateCompiler.CpsLayout>? cpsLayouts = null;
        Dictionary<int, byte[]>? indexGraphs = null;
        Dictionary<int, int>? regionAliases = null;
        foreach (var method in type.GetMethods(
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
        {
            int slot;
            int functorId;
            if (methodInfo is not null && methodInfo.TryGetValue(method.Name, out var info))
            {
                int aid = Shumway.Core.AtomTable.Intern(info.Name, permanent: true).Id;
                functorId = Shumway.Core.FunctorTable.Intern(aid, info.Arity);
                slot = info.Slot;
            }
            else if (methodInfo is not null)
            {
                // The table names every predicate's method: one outside it is
                // a continuation method, a stub, or a method whose emission
                // failed, a body that only throws.
                continue;
            }
            else if (!method.Name.StartsWith("P_")) continue;
            else
            {
                int u1 = method.Name.IndexOf('_');
                int u2 = method.Name.IndexOf('_', u1 + 1);
                int u3 = method.Name.IndexOf('_', u2 + 1);
                if (u1 < 0 || u2 < 0 || u3 < 0) continue;
                if (!int.TryParse(method.Name.AsSpan(u1 + 1, u2 - u1 - 1), out slot)) continue;
                if (!int.TryParse(method.Name.AsSpan(u2 + 1, u3 - u2 - 1), out functorId)) continue;
            }
            // The cast form rather than CreateDelegate<T>: net48 has only the
            // non-generic method, and an instance member with the right name
            // blocks extension-method fallback for the generic call shape.
            var del = (Shumway.Compiler.Il.PredicateDelegate)method.CreateDelegate(
                typeof(Shumway.Compiler.Il.PredicateDelegate));
            if (partsByMethod is not null && partsByMethod.TryGetValue(method.Name, out var partsLayout))
            {
                // The method is the first part. The predicate's delegate is
                // the head over all of them, and each part's is in its slot.
                var parts = new Shumway.Compiler.Il.PredicateDelegate[partsLayout.Methods.Length];
                parts[0] = del;
                for (int j = 1; j < parts.Length; j++)
                {
                    var partMethod = type.GetMethod(partsLayout.Methods[j],
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                        ?? throw new InvalidDataException(
                            $"Persisted IL of '{entry.ModuleName}': method {partsLayout.Methods[j]} is missing.");
                    parts[j] = (Shumway.Compiler.Il.PredicateDelegate)partMethod.CreateDelegate(
                        typeof(Shumway.Compiler.Il.PredicateDelegate));
                }
                for (int j = 0; j < parts.Length; j++) partSlots.Add((slot + 1 + j, parts[j]));
                (partsByFunctor ??= new())[functorId] = parts;
                del = Shumway.Compiler.Il.IlPredicateCompiler.PersistedPartsHead(parts, partsLayout);
            }
            if (cpsByMethod is not null && cpsByMethod.TryGetValue(method.Name, out var cpsLayout))
                (cpsLayouts ??= new())[functorId] = cpsLayout;
            bound.Add((slot, functorId, del, wakingMethods?.Contains(method.Name) == true));
            if (graphByMethod is not null
                && graphByMethod.TryGetValue(method.Name, out var graphBytes))
                (indexGraphs ??= new())[functorId] = graphBytes;
            // functorId here is the region ROOT's runtime fid; each
            // member's runtime fid maps to a marker at the member's entry cursor.
            if (regionMembersByMethod is not null
                && regionMembersByMethod.TryGetValue(method.Name, out var rMembers))
            {
                foreach (var (mName, mArity, mCursor) in rMembers)
                {
                    int mAid = Shumway.Core.AtomTable.Intern(mName, permanent: true).Id;
                    int mFid = Shumway.Core.FunctorTable.Intern(mAid, mArity);
                    (regionAliases ??= new())[mFid] =
                        Activation.EncodeResumeMarker(functorId, mCursor);
                }
            }
        }

        // Populate the static delegates array (multi-clause
        // self-reference). Once per loaded assembly — the field lives on the
        // loaded type, shared by every engine using this module.
        var dF = type.GetField(
            Shumway.Compiler.Il.PersistedIlBuilder.DelegatesFieldName,
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        if (dF is not null && bound.Count > 0)
        {
            int size = bound.Max(b => b.Slot) + 1;
            foreach (var (slot, _) in partSlots) size = Math.Max(size, slot + 1);
            var arr = new Shumway.Compiler.Il.PredicateDelegate[size];
            foreach (var (slot, _, del, _) in bound) arr[slot] = del;
            foreach (var (slot, del) in partSlots) arr[slot] = del;
            dF.SetValue(null, arr);
        }
        return new PersistedIlModule
        {
            Bound = bound,
            Parts = partsByFunctor,
            IndexGraphs = indexGraphs,
            RegionAliases = regionAliases,
            Type = type,
            CpsLayouts = cpsLayouts,
        };
    }

    // ---- process-wide static-region link cache ---------------
    // The static region links once per engine (caches it in
    // E._staticLink), but an EnginePool loading the same bundle N times still
    // ran N identical full-program links on each engine's first query. The
    // link is a pure function of the ordered predicate list (bytecode +
    // switch tables + call sites — all immutable) and the load offset, so
    // the result is shared process-wide, keyed by a content hash. The hash
    // covers the post-literal-remap bytecode bytes, so an engine whose
    // literal pools were populated in a different order simply misses and
    // links fresh — never a wrong hit. LinkResult is read-only downstream:
    // its bytecode is copied into each engine's persistent buffer (per-engine
    // Call→CallIl patches land in the copy), and static switch tables are
    // never mutated (in-place mutation applies to dynamics only).
    // A growth bound: a long-lived process churning distinct static programs
    // (a test suite, a REPL consulting repeatedly) would otherwise hold every
    // program image forever. Not a wholesale reset when full: another thread
    // linking one program then dropped the link two engines were sharing.
    private const int SharedStaticLinkCapacity = 64;
    private static readonly OldestOutCache<string, Shumway.Compiler.Wam.Linker.LinkResult>
        _sharedStaticLinks = new(SharedStaticLinkCapacity);
    private static readonly object _sharedStaticLinksLock = new();

    /// <summary>Test/diagnostic: the number of real static-region link runs
    /// (identical static programs link once for the whole process).</summary>
    internal static int StaticLinkBuildCount;

    /// <summary>Test/diagnostic (per-engine, so parallel tests can't perturb
    /// it): whether this engine's most recent static-region link came from
    /// the process-wide shared cache instead of a fresh link run.</summary>
    internal bool LastStaticLinkWasSharedHit;

    internal Shumway.Compiler.Wam.Linker.LinkResult GetOrLinkStatic(
        List<Shumway.Compiler.Wam.CompiledPredicate> staticPreds, int loadOffset)
    {
        var aliases = E.BareLibraryAliases();
        string key = StaticLinkKey(staticPreds, loadOffset, aliases);
        lock (_sharedStaticLinksLock)
        {
            if (_sharedStaticLinks.Find(key) is { } hit)
            {
                LastStaticLinkWasSharedHit = true;
                return hit;
            }
            LastStaticLinkWasSharedHit = false;
            var link = new Shumway.Compiler.Wam.Linker
            {
                // Superseded predicate versions a reconsult left behind: laid
                // out, owning nothing, so the code after them keeps its
                // address (PrologEngine.OrderStaticRegion).
                DeadIndices = E.StaticDeadIndices,
                Aliases = aliases,
            }.Link(staticPreds, loadOffset: loadOffset);
            System.Threading.Interlocked.Increment(ref StaticLinkBuildCount);
            _sharedStaticLinks.Add(key, link);
            return link;
        }
    }

    /// <summary>Content fingerprint of the static link inputs: load offset
    /// plus, per predicate in order, functor id, bytecode bytes, and the
    /// switch-table content (keys/values/default live outside the bytecode)
    /// and call-site table (drives the linker's resolution), and the aliases
    /// the link resolves bare names through.</summary>
    private static string StaticLinkKey(
        List<Shumway.Compiler.Wam.CompiledPredicate> staticPreds, int loadOffset,
        IReadOnlyDictionary<int, int>? aliases)
    {
        using var sha = new ContentHash();
        var word = new byte[4];
        void AddInt(int v)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(word, v);
            sha.AppendData(word);
        }
        AddInt(loadOffset);
        AddInt(aliases?.Count ?? 0);
        if (aliases is not null)
            foreach (var (from, to) in aliases) { AddInt(from); AddInt(to); }
        AddInt(staticPreds.Count);
        foreach (var p in staticPreds)
            sha.AppendData(_linkDigests.GetValue(p, LinkDigest));
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    // A compiled predicate does not change, so what it gives the key is
    // computed once: hashing every predicate's bytecode at each link of the
    // static region cost the size of the program per consult.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        Shumway.Compiler.Wam.CompiledPredicate, byte[]> _linkDigests = new();

    private static byte[] LinkDigest(Shumway.Compiler.Wam.CompiledPredicate p)
    {
        using var sha = new ContentHash();
        var word = new byte[4];
        void AddInt(int v)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(word, v);
            sha.AppendData(word);
        }
        AddInt(p.FunctorId);
        AddInt(p.Bytecode.Length);
        sha.AppendData(p.Bytecode);
        AddInt(p.SwitchTables.Count);
        foreach (var t in p.SwitchTables)
        {
            AddInt(t.DefaultAddress);
            AddInt(t.MissAddress);
            AddInt(t.Count);
            for (int i = 0; i < t.Count; i++) { AddInt(t.Keys[i]); AddInt(t.Values[i]); }
        }
        AddInt(p.CallSites.Count);
        foreach (var c in p.CallSites)
        {
            AddInt(c.OpcodeOffset);
            AddInt(c.CalleeFunctorId);
            AddInt(c.IsExecute ? 1 : 0);
        }
        // ADR-035 — the debug metadata is part of the identity, even though it is
        // not part of the bytecode. Two programs can compile to byte-identical code
        // and be written on entirely different lines: the stop sites and the frame
        // maps are what tell them apart. Leaving them out of the key let one
        // program's link be handed to another, which then reported its neighbour's
        // source positions — a debugger showing the wrong file, with no error
        // anywhere.
        AddInt(p.DebugStops.Count);
        foreach (var s in p.DebugStops)
        {
            AddInt(s.Offset);
            AddInt(s.SiteId);
        }
        AddInt(p.DebugFrames.Count);
        foreach (var f in p.DebugFrames)
        {
            AddInt(f.Start);
            AddInt(f.End);
            AddInt(f.HasFrame ? 1 : 0);
            AddInt(f.Variables.Count);
            foreach (var v in f.Variables)
            {
                AddInt(v.Slot);
                sha.AppendData(System.Text.Encoding.UTF8.GetBytes(v.Name));
            }
        }
        return sha.GetHashAndReset();
    }

    /// <summary>SHUMWAY_BUNDLE_DIAG audit: recompute every patch site's
    /// runtime value from its name and compare with the four bytes the
    /// patch pass wrote moments ago. Agreement proves the id tables were
    /// stable across the application; a mismatch names the exact site,
    /// what was written, and what the table answers now.</summary>
    private static void VerifyIlPatches(byte[] ilBytes, byte[] patchTable, string moduleName)
    {
        var sites = Shumway.Compiler.Il.IlPatchSiteCodec.Decode(patchTable);
        int bad = 0;
        foreach (var s in sites)
        {
            int off = s.AbsoluteByteOffset;
            if (off < 0 || off + 4 > ilBytes.Length) continue;
            int written = ilBytes[off]
                | (ilBytes[off + 1] << 8)
                | (ilBytes[off + 2] << 16)
                | (ilBytes[off + 3] << 24);
            int expect;
            switch (s.Kind)
            {
                case Shumway.Compiler.Il.IlPatchKind.Atom:
                    expect = Shumway.Core.AtomTable.Intern(s.Name).Id;
                    break;
                case Shumway.Compiler.Il.IlPatchKind.Functor:
                {
                    int aid = Shumway.Core.AtomTable.Intern(s.Name).Id;
                    expect = Shumway.Core.FunctorTable.Intern(aid, s.Arity);
                    break;
                }
                case Shumway.Compiler.Il.IlPatchKind.ResumeMarker:
                {
                    int aid = Shumway.Core.AtomTable.Intern(s.Name).Id;
                    int fid = Shumway.Core.FunctorTable.Intern(aid, s.Arity);
                    expect = Shumway.Core.Activation.EncodeResumeMarker(fid, s.Cursor);
                    break;
                }
                case Shumway.Compiler.Il.IlPatchKind.Image:   // ADR-063
                    expect = Shumway.Core.TermImageTable.Intern(s.Image!);
                    break;
                case Shumway.Compiler.Il.IlPatchKind.Builtin:
                    expect = ResolveBuiltinPatch(s.Name, s.Arity);
                    break;
                case Shumway.Compiler.Il.IlPatchKind.ResumeMarkerRange:
                    expect = ResolveMarkerRun(s);
                    break;
                default: continue;
            }
            if (written != expect)
            {
                bad++;
                Console.Error.WriteLine(
                    $"[bundle-diag-child] {moduleName}: PATCH-MISMATCH "
                    + $"{s.Kind} {s.Name}/{s.Arity} at 0x{off:X}: "
                    + $"written=0x{written:X8} table-now=0x{expect:X8}");
            }
        }
        Console.Error.WriteLine(
            $"[bundle-diag-child] {moduleName}: patch-verify "
            + $"{sites.Count - bad}/{sites.Count} stable");
    }

    /// <summary>Resolves a <see cref="Shumway.Compiler.Il.IlPatchKind.Builtin"/>
    /// patch to this process's registry id. Builtin ids are assigned in
    /// registration order, which is not process-portable — the name/arity
    /// pair is. A missing builtin fails loudly with its name: a silent 0
    /// would dispatch builtin #0 and reproduce the misdispatch this patch
    /// kind exists to kill.</summary>
    private static int ResolveBuiltinPatch(string name, int arity)
    {
        int aid = Shumway.Core.AtomTable.Intern(name, permanent: true).Id;
        int fid = Shumway.Core.FunctorTable.Intern(aid, arity);
        if (!Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out int builtinId))
            throw new InvalidDataException(
                $"Persisted IL references builtin {name}/{arity}, which is not "
                + "registered in this process.");
        return builtinId;
    }

    /// <summary>Reserves every run of markers a region of the module decodes by
    /// subtraction, before a marker of the run is interned alone (by the index's
    /// member aliases, by the patches in their own order): interned one by one
    /// the run would not be consecutive.</summary>
    private static void ReserveMarkerRuns(byte[]? patchTable)
    {
        if (patchTable is not { Length: > 0 }) return;
        foreach (var s in Shumway.Compiler.Il.IlPatchSiteCodec.Decode(patchTable))
            if (s.Kind == Shumway.Compiler.Il.IlPatchKind.ResumeMarkerRange)
                ResolveMarkerRun(s);
    }

    private static int ResolveMarkerRun(Shumway.Compiler.Il.IlPatchSite s)
    {
        int aid = Shumway.Core.AtomTable.Intern(s.Name, permanent: true).Id;
        int fid = Shumway.Core.FunctorTable.Intern(aid, s.Arity);
        return Shumway.Core.Activation.ReserveResumeMarkerRange(fid, s.Cursor, s.Count);
    }

    private static void ApplyIlPatches(byte[] ilBytes, byte[] patchTable)
    {
        var sites = Shumway.Compiler.Il.IlPatchSiteCodec.Decode(patchTable);
        foreach (var s in sites)
            if (s.Kind == Shumway.Compiler.Il.IlPatchKind.ResumeMarkerRange)
                ResolveMarkerRun(s);
        foreach (var s in sites)
        {
            int runtimeValue;
            switch (s.Kind)
            {
                case Shumway.Compiler.Il.IlPatchKind.Atom:
                    runtimeValue = Shumway.Core.AtomTable.Intern(s.Name, permanent: true).Id;
                    break;
                case Shumway.Compiler.Il.IlPatchKind.Functor:
                {
                    int aid = Shumway.Core.AtomTable.Intern(s.Name, permanent: true).Id;
                    runtimeValue = Shumway.Core.FunctorTable.Intern(aid, s.Arity);
                    break;
                }
                case Shumway.Compiler.Il.IlPatchKind.ResumeMarker:
                {
                    int aid = Shumway.Core.AtomTable.Intern(s.Name, permanent: true).Id;
                    int fid = Shumway.Core.FunctorTable.Intern(aid, s.Arity);
                    runtimeValue = Shumway.Core.Activation.EncodeResumeMarker(fid, s.Cursor);
                    break;
                }
                case Shumway.Compiler.Il.IlPatchKind.Image:   // ADR-063
                    runtimeValue = Shumway.Core.TermImageTable.Intern(s.Image!);
                    break;
                case Shumway.Compiler.Il.IlPatchKind.Builtin:
                    runtimeValue = ResolveBuiltinPatch(s.Name, s.Arity);
                    break;
                case Shumway.Compiler.Il.IlPatchKind.ResumeMarkerRange:
                    runtimeValue = ResolveMarkerRun(s);
                    break;
                default:
                    throw new InvalidDataException(
                        $"Unknown IL patch kind {(int)s.Kind}.");
            }

            int off = s.AbsoluteByteOffset;
            if (off < 0 || off + 4 > ilBytes.Length)
                throw new InvalidDataException(
                    $"IL patch site at offset 0x{off:X8} is out of range "
                    + $"(IL buffer is {ilBytes.Length} bytes).");
            // Defensive sanity: the four bytes currently at the offset
            // must equal the recorded sentinel. If they don't, the
            // patch table is desynchronised from the .dll — fail loudly
            // rather than silently writing into the wrong instruction.
            int current = ilBytes[off]
                | (ilBytes[off + 1] << 8)
                | (ilBytes[off + 2] << 16)
                | (ilBytes[off + 3] << 24);
            if (current != s.Sentinel)
                throw new InvalidDataException(
                    $"IL patch site for {s.Kind} {s.Name}/{s.Arity} at "
                    + $"offset 0x{off:X8} holds 0x{current:X8}, expected "
                    + $"sentinel 0x{s.Sentinel:X8} — patch table out of "
                    + $"sync with the embedded .dll.");
            ilBytes[off] = (byte)(runtimeValue & 0xFF);
            ilBytes[off + 1] = (byte)((runtimeValue >> 8) & 0xFF);
            ilBytes[off + 2] = (byte)((runtimeValue >> 16) & 0xFF);
            ilBytes[off + 3] = (byte)((runtimeValue >> 24) & 0xFF);
        }
    }

    /// <summary>registers a source-less bundle entry's
    /// predicates with the engine without going through
    /// <see cref="ConsultString"/>. Populates the per-module
    /// <see cref="ModuleManifest"/> from the entry's
    /// <see cref="BundleEntry.Defined"/> list (publics → public set,
    /// dynamics → dynamic set + engine-wide <c>E._dynStore.Functors</c>),
    /// then decodes the entry's <see cref="BundleEntry.CompiledBytecode"/>
    /// and registers each predicate in
    /// <see cref="E._precompiledStaticPredicates"/>. The next
    /// <see cref="SetupQueryFromTerm"/> appends those predicates to
    /// the static-link region so call sites resolve identically to
    /// the source-carrying path. The bytecode is byte-identical to
    /// what <see cref="SetupQueryFromTerm"/> would have produced
    ///.</summary>
    /// <summary>Decodes a bundle entry's <see cref="BundleEntry.CompiledBytecode"/>,
    /// remaps its module-local literal ids into the engine's shared pools (see
    /// <see cref="RemapPrecompiledLiterals"/>), records the module, and warms its IL
    /// when Tier 1 is enabled. The single decode path shared by the source-less
    /// <see cref="LoadEntryFromBytecode"/> and the source-carrying
    /// <see cref="LoadBundleCore"/> loop.
    ///
    /// <para><paramref name="registerStaticPredicates"/> — true only for the
    /// source-less path: there the bytecode is the definition, so each predicate
    /// goes into <see cref="E._precompiledStaticPredicates"/>. For a source-carrying
    /// entry the source consult is the truth and the bytecode is only an IL-warm /
    /// skip-compile cache, so it is not registered there.</para></summary>
    /// <summary>Binds one entry's persisted Tier-1 IL into this engine — clone +
    /// patch + Assembly.Load + delegate binding, done once per IL content for the
    /// whole process (GetOrLoadPersistedIl, cached like the native libraries); a
    /// second call replays only the per-engine registrations. First-wins, so it
    /// is idempotent and safe to call both from LoadEntryFromBytecode (before its
    /// warm) and the whole-bundle pass. No-op for an entry without persisted IL
    /// or under Native AOT (the bytecode is used instead).</summary>
    private void BindPersistedIlForEntry(BundleEntry entry)
    {
        if (entry.CompiledIl is null || entry.CompiledIl.Length == 0
            || !Shumway.Core.RuntimeCaps.SupportsRuntimeCodegen)
            return;
        // ADR-059 (Arity amendment): the prelude was linked again.
        if (E._preludeCodeWithheld && entry.ModuleName == Prelude.ModuleName) return;
        if (entry.CompiledIlEntries is not { Length: > 0 } table)
        {
            // No table (an old or a hand-built bundle): nothing says which
            // predicate is which before the image loads, so all bind now.
            if (LoadedModule(entry) is { } untabled)
                foreach (var (_, functorId, del, wakes) in untabled.Bound)
                    E.IlPromotion.RegisterBoundDelegate(functorId, del, wakes, fromBundle: true,
                        selfTailSnapshot: E._dynStore.IsDynamic(functorId));
            return;
        }
        var index = ReadPersistedIndex(table, entry.CompiledIlPatches);
        // Nothing is compiled at load. A predicate whose bytecode the engine
        // has runs on it until it has earned its code (ADR-061), and the
        // compile worker binds it then, from the image a worker loaded while
        // the engine started (PreloadPersistedIl); one with no bytecode (--strip-wam)
        // has its delegate bound now, and so does a region's root that a
        // member with no bytecode enters through its alias. With a threshold
        // of zero every delegate is bound now, except the engine's own
        // prelude's: it waits for the IL tier, as an engine with the tier off
        // runs Tier-0.
        bool followsTier = LibraryBundles.IsBakedPrelude(entry);
        bool atLoad = E.IlPromotion.PersistedThreshold <= 0 && !followsTier;
        HashSet<int>? withBytecode = null;
        if (LoadsFromBytecode(entry)
            && E._precompiledModules.TryGetValue(entry.ModuleName, out var precompiled))
        {
            withBytecode = new HashSet<int>();
            foreach (var pred in precompiled.Predicates)
                if (pred.Bytecode.Length > 0) withBytecode.Add(pred.FunctorId);
        }
        HashSet<int>? aliasRoots = null;
        if (index.RegionAliases is not null && withBytecode is not null)
            foreach (var (member, marker) in index.RegionAliases)
                if (!withBytecode.Contains(member))
                    (aliasRoots ??= new()).Add(Activation.DecodeResumeMarker(marker).FunctorId);
        PersistedIlModule? module = null;
        bool unbindable = false, offered = false;
        foreach (var (functorId, wakes, hasCps, cost, tries, snapshotClauses, snapshotAlternatives) in index.Predicates)
        {
            int fid = functorId;
            if (E._dynStore.IsDynamic(fid))
            {
                // A dynamic predicate's snapshot holds the clauses the bundle had:
                // it stands for the predicate only while they are all it has. Two
                // libraries seed attribute_goals/4, and either snapshot alone drops
                // the other's residual goals. Otherwise the snapshot of every
                // clause compiles at its first call, as a sole bundle's would run.
                if (!SnapshotIsWhole(fid, snapshotClauses))
                {
                    E.IlPromotion.MarkPrime(fid);
                    continue;
                }
                NoteBakedSnapshot(fid, snapshotAlternatives);
            }
            if (!atLoad && withBytecode?.Contains(fid) != false && aliasRoots?.Contains(fid) != true)
            {
                E.IlPromotion.OfferPersisted(fid, wakes, E._dynStore.IsDynamic(fid),
                    () => BindOffered(entry, fid), _ => WarnUnbindable(entry), cost, followsTier, tries);
                offered |= E.IlPromotion.HasOffer(fid);
                continue;
            }
            if (unbindable) continue;
            module ??= LoadedModule(entry);
            if (module is null)
            {
                unbindable = true;
                continue;
            }
            if (module.DelegateOf(fid) is not { } del) continue;
            E.IlPromotion.RegisterBoundDelegate(fid, del, wakes, fromBundle: true,
                selfTailSnapshot: E._dynStore.IsDynamic(fid));
            var bound = module;
            if (hasCps) E.IlPromotion.OfferBoundCps(fid, del, () => bound.BindCps(fid), cost);
        }
        // A stripped indexed predicate carries its dispatch graph in the bundle,
        // decoded here by runtime functor id. Without a WAM body the delegate
        // would otherwise have nothing to rebuild the switch model from.
        if (index.IndexGraphs is not null)
            foreach (var kv in index.IndexGraphs)
                E._persistedIndexGraphs.Add(kv.Key, kv.Value);
        // A region method publishes its members' entry cursors; the alias marker
        // dispatches the region delegate at the member's entry.
        if (index.RegionAliases is not null)
            foreach (var kv in index.RegionAliases)
                E._regionMemberAliases[kv.Key] = kv.Value;
        if (offered) PreloadPersistedIl(entry);
    }

    // Entries whose image is queued to load ahead (by reference: an engine
    // pool's engines share the entries).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BundleEntry, object>
        _preloadQueued = new();
    private static readonly object _preloadLock = new();

    /// <summary>Loads the image of code on offer on a worker, behind every
    /// compile, while the engine starts: the first predicate to earn its code
    /// would otherwise wait for it in the middle of the run, about 200 ms for
    /// the prelude's. A load that fails is reported by the first bind, as
    /// before.</summary>
    private static void PreloadPersistedIl(BundleEntry entry)
    {
        lock (_preloadLock)
        {
            if (_preloadQueued.TryGetValue(entry, out _)) return;
            _preloadQueued.Add(entry, _preloadLock);
        }
        IlCompileWorker.RunAsync(() => GetOrLoadPersistedIl(entry), (_, _) => { }, lowPriority: true);
    }

    private bool SnapshotIsWhole(int functorId, int snapshotClauses)
        => snapshotClauses > 0
            && E._dynStore.TryGetClauses(functorId, out var live) && live.Count == snapshotClauses;

    // ADR-015, amendment of 2026-12-07: a call runs in the bundle's snapshot
    // with no guard to say so, so the first change of the predicate under
    // arity_compat looks for its choice points over the whole stack. The
    // clauses are the store's now, all the snapshot was compiled from.
    private void NoteBakedSnapshot(int functorId, int[]? alternatives)
    {
        if (alternatives is null || !E._dynStore.TryGetClauses(functorId, out var clauses))
        {
            E.IlPromotion.NoteBakedSnapshot(functorId, null);
            return;
        }
        E.IlPromotion.NoteBakedSnapshot(functorId, new BakedSnapshot(clauses.ToArray(), alternatives));
        E.HeldFloorOf(functorId).Lower(0);
    }

    // The entry's image, loaded now, on the caller's thread; null (after a
    // warning) when this runtime cannot bind it.
    private PersistedIlModule? LoadedModule(BundleEntry entry)
    {
        var module = GetOrLoadPersistedIl(entry);
        if (module is null) WarnUnbindable(entry);
        return module;
    }

    // The image loaded but its type could not surface — on .NET Framework
    // this is a bundle whose IL was emitted by the .NET 10 toolchain
    // (System.Private.CoreLib refs Framework cannot resolve). Correctness
    // survives on the bytecode, but silently losing the persisted tier hides a
    // real deployment mistake. Engine thread only.
    private void WarnUnbindable(BundleEntry entry)
    {
        if (!E._warnedIlUnbindable.Add(entry.ModuleName)) return;
        E.Warn($"bundle entry '{entry.ModuleName}': persisted IL could not "
            + "be bound on this runtime; using bytecode."
#if NETFRAMEWORK
            + " A bundle for a .NET Framework host must be linked with the"
            + " net48 build of shumway-link."
#endif
            );
    }

    // On the compile worker: the entry's image loaded (once per process), and
    // the predicate's method and continuation methods compiled.
    private static (Shumway.Compiler.Il.PredicateDelegate, Shumway.Compiler.Il.IlPredicateCompiler.CpsCode?)
        BindOffered(BundleEntry entry, int functorId)
    {
        var module = GetOrLoadPersistedIl(entry)
            ?? throw new InvalidOperationException(
                $"bundle entry '{entry.ModuleName}': its persisted IL cannot be bound on this runtime.");
        var del = module.DelegateOf(functorId)
            ?? throw new InvalidOperationException(
                $"bundle entry '{entry.ModuleName}': no compiled method for functor {functorId}.");
        // The head of a predicate in parts is compiled already: its parts are not.
        if (module.Parts is not null && module.Parts.TryGetValue(functorId, out var parts))
            foreach (var part in parts)
                System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(part.Method.MethodHandle);
        else
            System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(del.Method.MethodHandle);
        Shumway.Compiler.Il.IlPredicateCompiler.CpsCode? cps = null;
        if (module.CpsLayouts?.ContainsKey(functorId) == true)
        {
            // Without them the predicate runs on its delegate.
            try { cps = module.BindCps(functorId); }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                                           or MissingMethodException)
            {
            }
        }
        return (del, cps);
    }

    private Shumway.Compiler.Wam.CompiledModule DecodeAndRegisterPrecompiledModule(
        BundleEntry entry, bool registerStaticPredicates)
    {
        var module = CompiledModuleCodec.Decode(entry.CompiledBytecode!);
        // Remap compile-time, module-local float/string/bigint literal ids into the
        // engine's one shared E._literalPools (mutating the freshly-decoded bytecode in
        // place) — else a static literal reads whatever value sits at that id in the
        // merged pool (the two-float bug). Afterward every id indexes the live pool,
        // so IL float value-baking reads E._literalPools.Floats directly.
        E.RemapPrecompiledLiterals(module);
        E._precompiledModules[entry.ModuleName] = module;
        // Register the predicates but do not eagerly IL-compile them here.
        // A t0 bundle (no persisted IL) has nothing bound, so a load-time
        // warm-all would IL-compile every static predicate — ~900 on a clpz
        // bundle, ~1.5 s of load — most of which never run hot. Lazy is the
        // default: a predicate promotes at runtime once its invocation counter
        // crosses the threshold (background compile). A program that wants the
        // whole set hot up front calls compile_all/0 explicitly. (Persisted IL
        // is already bound by BindPersistedIlForEntry, independent of this.)
        if (registerStaticPredicates)
            foreach (var pred in module.Predicates)
            {
                E._precompiledStaticPredicates[pred.FunctorId] = pred;
                // Keep the runtime meta-helper counter above every bundled
                // helper id so a query-setup re-transform of this module's
                // dynamic clauses can't mint a colliding `mod$$shum_disj_N` fid.
                E.ObserveBundleHelperId(pred.FunctorId);
            }
        return module;
    }

    /// <summary>Loads a source-less entry: declares its module (exports,
    /// imports, dynamic predicates and their clauses, hooks) and then loads
    /// its code. With <paramref name="deferCode"/> only the first half runs
    /// (ADR-075: a module of an attached library), and
    /// <see cref="LoadEntryCode"/> runs the second when the module is brought
    /// in. Answers whether the entry's shipped clauses were read.</summary>
    private bool LoadEntryFromBytecode(BundleEntry entry, bool compiledUnderArity, bool deferCode = false)
    {
        if (entry.CompiledBytecode is null)
            throw new InvalidOperationException(
                $"LoadEntryFromBytecode: entry '{entry.ModuleName}' has no compiled bytecode.");

        // The precompiled set is about to grow; StaticHeadFunctors folds it
        // in, so its cache must not survive this load.
        E.DropStaticClauseCaches();

        // Resolve the manifest under the entry's module name. The
        // contract here mirrors ConsultString's "explicit module"
        // path (PrologEngine.cs:2792) — `:- module(name).` would have
        // landed us in the same place. A subsequent source-carrying
        // load of the same module name is allowed to extend it
        // (consistent with the "rolling user module" pattern), but
        // each predicate id is at most once in the precompiled set.
        if (!E._modules.TryGetValue(entry.ModuleName, out var manifest))
        {
            manifest = new ModuleManifest(entry.ModuleName);
            E._modules[entry.ModuleName] = manifest;
        }
        if (compiledUnderArity) manifest.PrivatesAreApart = true;

        // ADR-040 — restore the module's source dialect so a source-stripped
        // linked library keeps its dialect-sensitive builtin behaviour at runtime.
        if (entry.Dialect is not null)
        {
            manifest.Dialect = entry.Dialect;
            E.NoteDialectedModule();
        }

        // ADR-038 — reconstruct the export-qualification + import table so runtime
        // variable-meta-call resolution matches what the source consult produced.
        if (entry.IsExportQualified)
        {
            manifest.IsExportQualified = true;
            // ADR-038 (amendment): the world the module was compiled in, the
            // bundle's, not the flag the engine has now: an engine library
            // loaded by text read under arity_compat owns its dynamics, as
            // its code, compiled without the flag, expects.
            manifest.OwnsDynamics = !compiledUnderArity;
        }
        // ADR-056: what a goal built at run time hands to them takes its module.
        E.RecordMetaTemplates(entry.ModuleName, entry.MetaPredicates);
        foreach (var ex in entry.Exports)
            manifest.ExportFunctors.Add(Shumway.Core.FunctorTable.Intern(
                Shumway.Core.AtomTable.Intern(ex.Name, permanent: true).Id, ex.Arity));
        foreach (var imp in entry.Imports)
            manifest.Imports[Shumway.Core.FunctorTable.Intern(
                Shumway.Core.AtomTable.Intern(imp.Pred.Name, permanent: true).Id,
                imp.Pred.Arity)] = imp.Source;

        // A baked prelude is still the prelude: its predicates are library
        // predicates, and predicate_property/2 must report them built_in,
        // current_predicate/1 must skip them and listing/1 must not show
        // them — exactly as the live consult records (ConsultPipeline's
        // preludeSource path). Without this a FromBundle engine (every
        // --exe, WebShumway) answered predicate_property(findall(_,_,_), _)
        // with plain failure.
        bool isPrelude = entry.ModuleName == Prelude.ModuleName;
        if (isPrelude)
        {
            var multifile = new HashSet<int>();
            foreach (var pi in Prelude.MultifileDeclarations)
                multifile.Add(Shumway.Core.FunctorTable.Intern(
                    Shumway.Core.AtomTable.Intern(pi.Name, permanent: true).Id, pi.Arity));
            manifest.MultifileFunctors.UnionWith(multifile);
            E.RecordDeclaredEmpty(null, multifile);
        }

        foreach (var d in entry.Defined)
        {
            int fid = Shumway.Core.FunctorTable.Intern(
                Shumway.Core.AtomTable.Intern(d.Indicator.Name, permanent: true).Id,
                d.Indicator.Arity);
            // Statics only: the live consult records clause heads, so a
            // clauseless `:- dynamic` prelude predicate stays out — the
            // seeds loop below adds the ones that ship initial clauses.
            if (isPrelude && d.Visibility != PredicateVisibility.Dynamic)
                E._preludeFunctors.Add(fid);
            // ADR-059 (Arity amendment): an arity program's public or
            // dynamic predicate of a prelude name is the program's.
            if (!isPrelude && E._arityProgramLoaded
                && d.Visibility is PredicateVisibility.Public or PredicateVisibility.Dynamic
                && E._preludeFunctors.Contains(fid))
                E.NoteReplacedByProgram(fid);
            if (d.Visibility == PredicateVisibility.Public)
            {
                manifest.PublicFunctors.Add(fid);
                E.NotePublicOwner(entry.ModuleName, fid);
            }
            else if (d.Visibility == PredicateVisibility.Dynamic)
            {
                manifest.DynamicFunctors.Add(fid);
                // The object names the predicate bare; a module that owns its
                // dynamics keys it by its name (ADR-038, amendment), as the
                // consult that compiled the object did.
                int key = manifest.OwnsDynamics
                    ? PrologEngine.MangleFunctor(entry.ModuleName, fid) : fid;
                E._dynStore.MarkDynamic(key);
                // The declaring module, as a consult records it: compiling a
                // library over this bundle must not declare or seed the
                // bundle's dynamics in its own object (ADR-038 §4). First
                // declarer wins.
                if (!E._dynamicDeclaringModule.ContainsKey(key))
                    E._dynamicDeclaringModule[key] = string.IsNullOrEmpty(entry.ModuleName)
                        ? PrologEngine.DefaultModuleName : entry.ModuleName;
                if (!E._dynStore.HasClauses(key))
                    E._dynStore[key] = new List<Clause>();
            }
            // An expansion hook is global, as the consult that compiled this
            // module made it (see the shipped clauses below).
            else if (PrologEngine.IsGlobalHookFunctor(fid)) { }
            else // Local — record the bare fid so query setup can fold
                 // it into the module's locals.
            {
                if (!E._precompiledModuleLocals.TryGetValue(entry.ModuleName, out var localSet))
                {
                    localSet = new HashSet<int>();
                    E._precompiledModuleLocals[entry.ModuleName] = localSet;
                }
                localSet.Add(fid);
            }
        }

        // The raw static clauses back clause/2 and listing/1 exactly as
        // the consult of the same source would (privacy is judged at
        // clause/2 time). Shipped, not compiled: the entry's bytecode is
        // what runs. Never for the prelude: its predicates are builtins.
        // An expansion hook's clauses are the exception: compiled from source,
        // as the consult that built this module left them, they join the one
        // global hook that every later consult runs, each body resolved in its
        // module. The entry's bytecode holds them as a local of the module,
        // which expands nothing: a library that exists to install a hook
        // (Scryer's atts) did nothing for a program loaded after it.
        bool joinedHook = false;
        // Deferred with the code, unless the module has clauses of a hook,
        // which join the global hook now.
        bool readClauses = !isPrelude && (!deferCode || DefinesGlobalHook(entry));
        if (readClauses)
            foreach (var encoded in entry.ClauseTerms)
            {
                var clause = TermCodec.DecodeClause(encoded);
                if (ConsultPipeline.IsHookClauseHead(clause))
                {
                    manifest.Clauses.Add(clause);
                    joinedHook = true;
                }
                else manifest.ShippedClauses.Add(clause);
            }
        if (joinedHook)
        {
            E._hookIndexValid = false;
            foreach (int hookFid in PrologEngine.GlobalHookFunctors)
                E.InvalidateIlForFunctor(hookFid, load: true);
        }

        // seed _dynamicClauses with the source-declared
        // clauses of every `:- dynamic foo/N.` predicate. Mirrors what
        // ConsultString does (PrologEngine.cs:3318-3341) — without
        // this, dispatch / clause/2 / retract would see an empty
        // dynamic store and the predicate would behave as if it had
        // no clauses. TermCodec rehydrates the AST so
        // SetupQueryFromTerm's downstream PredicateCompiler builds
        // the dynamic trampoline with check_visible entries pointing
        // at born=current-gen / died=MAX initial clauses.
        foreach (var seed in entry.DynamicSeeds)
        {
            int bareFid = Shumway.Core.FunctorTable.Intern(
                Shumway.Core.AtomTable.Intern(seed.Indicator.Name, permanent: true).Id,
                seed.Indicator.Arity);
            int fid = bareFid;
            // A module that owns its dynamics keys them by its name; the seed
            // names the predicate bare (ADR-038, amendment). Its multifile
            // predicate is its own too: what other sources gave it is in the
            // seed, each clause's body qualified with its source.
            if (manifest.OwnsDynamics)
                fid = PrologEngine.MangleFunctor(entry.ModuleName, fid);
            // Mirror the live consult exactly: it records the heads of
            // clauses in the source, so a `:- dynamic` prelude predicate
            // joins only when it ships initial clauses. '$wfs_active' (no
            // clauses, asserted by the WFS driver) must not join — marked
            // built_in it would trip the prelude clause/2 privacy guard the
            // tabling driver reads it through.
            if (isPrelude && seed.EncodedClauses.Count > 0)
                E._preludeFunctors.Add(fid);
            // ADR-075, decision 9: an attached library's clauses wait for the
            // predicate's first touch, those of a module brought in at the
            // attach too, so the predicate gets them in the library's order.
            if (E._attachingLibrary is not null && !isPrelude)
            {
                if (seed.EncodedClauses.Count > 0)
                    E.NotePendingSeed(fid, bareFid,
                        manifest.OwnsDynamics ? entry.ModuleName : null, seed);
                if (entry.ModuleName != PrologEngine.DefaultModuleName && !seed.Multifile)
                    E._dynamicSeedModule[fid] = entry.ModuleName;
                continue;
            }
            // Loaded now: after the clauses attached libraries hold for it.
            E.InstallPendingClauses(E._liveConsultEngine, fid);
            bool hadClauses = E._dynStore.TryGetClauses(fid, out var prior)
                && prior.Count > 0;
            foreach (var encoded in seed.EncodedClauses)
            {
                var clause = TermCodec.DecodeClause(encoded);
                E._clausesFromBundles?.Add(clause);
                E._dynStore.AppendClause(fid, clause);
            }
            if (seed.EncodedClauses.Count > 0)
            {
                // Every dynamic-store mutation funnels through
                // InvalidateDynamicCache — the ADR-015 generation, the
                // compiled-form drop, the ADR-023 eviction. This append is a
                // mutation like any other, and skipping the funnel left the
                // compiled trampoline's first-argument switch without the new
                // clauses' keys: with two libraries seeding one hook
                // (verify_attributes/4), a bound-module call missed the
                // second library's clause and failed while clause/2 saw it —
                // freeze/2 broke if coroutining loaded after clpfd.
                E.InvalidateDynamicCache(fid);
                // ADR-023 priming — a bundle's `:- dynamic`/`:- visible`
                // predicate shipped with clauses runs as its Tier-1 IL
                // snapshot from the first call (evictable on the first
                // mutation). Only when this entry is the slot's sole
                // contributor: the snapshot holds this entry's clauses, and
                // over a shared slot it would run a subset.
                if (!hadClauses)
                    E.IlPromotion.MarkPrime(fid);
            }
            // remember which module these clauses came from.
            // The entry's static bytecode was mangled by ShmoCompiler
            // under entry.ModuleName, so the query-setup rewrite of these
            // rehydrated clauses must run under the same module context
            // (module name + that module's locals) or a body call to a
            // module-local predicate stays bare while its target is
            // `module$name`-mangled. Not for multifile seeds: their clauses
            // were pre-mangled at compile time under their origin module,
            // and one fid holds several modules' contributions — a single
            // seed module would rewrite the other contributors' clauses
            // under the wrong locals.
            if (entry.ModuleName != PrologEngine.DefaultModuleName && !seed.Multifile)
                E._dynamicSeedModule[fid] = entry.ModuleName;
        }

        if (!deferCode) LoadEntryCode(entry, shippedClausesRead: true);
        return readClauses;
    }

    // Every entry was declared and its code waits: no static predicate and no
    // hook clause joined the program.
    private bool OnlyDeclared(IEnumerable<BundleEntry> entries)
    {
        foreach (var entry in entries)
            if (!LoadsFromBytecode(entry) || !E.IsCodePending(entry.ModuleName) || DefinesGlobalHook(entry))
                return false;
        return true;
    }

    private static bool DefinesGlobalHook(BundleEntry entry)
    {
        foreach (var d in entry.Defined)
            if (PrologEngine.IsGlobalHookFunctor(Shumway.Core.FunctorTable.Intern(
                    Shumway.Core.AtomTable.Intern(d.Indicator.Name, permanent: true).Id,
                    d.Indicator.Arity)))
                return true;
        return false;
    }

    /// <summary>The second half of <see cref="LoadEntryFromBytecode"/>: the
    /// entry's static clauses for clause/2, its native blocks, its bytecode
    /// and its persisted Tier-1 code.</summary>
    internal void LoadEntryCode(BundleEntry entry, bool shippedClausesRead, bool broughtIn = false)
    {
        E.DropStaticClauseCaches();
        if (!shippedClausesRead && entry.ModuleName != Prelude.ModuleName
            && E._modules.TryGetValue(entry.ModuleName, out var manifest))
            foreach (var encoded in entry.ClauseTerms)
            {
                var clause = TermCodec.DecodeClause(encoded);
                if (!ConsultPipeline.IsHookClauseHead(clause)) manifest.ShippedClauses.Add(clause);
            }

        // ADR-022 — repopulate this engine's native-block table so the baked
        // `'$native_run'('$nb$…', Vars)` dispatch (in the entry's bytecode) finds
        // its block at run time. The C statement source is re-parsed here (the C
        // symbol table is only needed for the compile-time inference, already
        // baked into the serialized vars); a malformed block would have failed at
        // compile, so a parse error here is a corrupt bundle — surfaced, not
        // swallowed.
        // ADR-024 — restore the `:- native` indicators + `:- c` prototypes so a
        // source-stripped bundle resolves native calls (the directive/prototypes
        // are not re-applied without re-consulting the source). Before the
        // blocks: a block's pointer locals are resolved against its globals.
        foreach (var pr in entry.NativeFunctions)
        {
            E.MarkNativeFunction(pr.Name, pr.Arity);
        }
        if (!string.IsNullOrEmpty(entry.NativeDecls))
            E.RegisterNativePrototypes(
                Shumway.Compiler.NativeC.CParser.ParseDeclarations(entry.NativeDecls!));
        foreach (var nb in entry.NativeBlocks)
        {
            var stmts = Shumway.Compiler.NativeC.CParser.ParseStatements(nb.RawText);
            E.AddNativeBlock(nb.Name, nb.Vars.ToArray(), stmts.ToArray(), nb.ScalarGlobals.ToArray());
        }

        // Decode + literal-remap + record (the bytecode is the definition here,
        // so register the static predicates), then offer the entry's persisted
        // Tier-1 IL: which predicates have bytecode decides what is bound now.
        // Idempotent — the whole-bundle pass re-runs it (cached).
        DecodeAndRegisterPrecompiledModule(entry, registerStaticPredicates: true);
        BindPersistedIlForEntry(entry);

        // The static program just changed shape — drop the cached
        // static link region so the next query rebuild picks up the
        // new predicates.
        // The module of an attached library was declared when the library
        // was attached (ADR-075): its code changes what is linked and nothing
        // a transform reads, so the derivation stays and so does every
        // compile. How it gets linked is the caller's (BringInModule).
        if (broughtIn)
        {
            E._skipCompileMergedCache = null;   // the precompiled cache grew
            return;
        }
        E._staticLink = null;
        E._staticPredicateCache.Clear();
        E._skipCompileMergedCache = null;   // static cache cleared
        E.InvalidatePersistent();
    }

    /// <summary>Save-state writes a snapshot of this engine's
    /// state to <paramref name="path"/> as a V6 .shum bundle.
    ///
    /// <para>Full mode (<paramref name="dynamicOnly"/> = false, the
    /// default) captures every source previously passed to
    /// <see cref="ConsultString"/> (in order, excluding the auto-
    /// loaded prelude) plus every currently asserted dynamic clause.
    /// <see cref="RestoreState"/> on a fresh engine reconstitutes
    /// equivalent state by replaying the consults and re-asserting
    /// the dynamic clauses.</para>
    ///
    /// <para>Dynamic-only mode (<paramref name="dynamicOnly"/> = true)
    /// skips the consult history and captures only the dynamic
    /// clauses — useful for persisting an application's facts
    /// without re-shipping the code that operates on them. Loaded
    /// with <see cref="RestoreState"/>, the clauses merge into the
    /// engine's current state via <c>assertz</c>, without resetting
    /// anything.</para></summary>
    public void SaveState(string path, bool dynamicOnly = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        BundleWriter.WriteToFile(BuildSnapshotBundle(dynamicOnly), path);
    }

    /// <summary>Save-state in-memory variant returning the
    /// serialized bundle bytes. Used by tests; the file-path overload
    /// is what user code typically calls.</summary>
    public byte[] SaveStateToBytes(bool dynamicOnly = false)
        => BundleWriter.ToBytes(BuildSnapshotBundle(dynamicOnly));

    private Bundle BuildSnapshotBundle(bool dynamicOnly)
    {
        E.InstallAllPendingClauses(null);
        var consultHistory = dynamicOnly
            ? (IReadOnlyList<string>)Array.Empty<string>()
            : E._consultHistory.ToArray();
        var dynamicSeeds = new List<ShmoDynamicSeed>();
        foreach (var (fid, clauses) in E._dynStore.Slots)
        {
            if (clauses.Count == 0) continue;
            var (atomId, arity) = FunctorTable.Lookup(fid);
            string name = AtomTable.GetById(atomId)?.Name
                ?? throw new InvalidOperationException(
                    $"SaveState: functor id {fid} has no atom-table entry.");
            var encoded = new byte[clauses.Count][];
            for (int i = 0; i < clauses.Count; i++)
                encoded[i] = TermCodec.EncodeClause(clauses[i]);
            dynamicSeeds.Add(new ShmoDynamicSeed(
                new PredicateRef(name, arity), encoded));
        }
        var snapshot = new BundleSnapshot(dynamicOnly, consultHistory, dynamicSeeds);
        // A saved state is the state of an engine: nothing builds it again.
        return new Bundle(Array.Empty<BundleEntry>(), foreignAssemblies: null, snapshot)
        {
            Recipe = new BundleRecipe { Tool = "save_state" },
        };
    }

    /// <summary>Save-state restores a snapshot previously
    /// written by <see cref="SaveState"/>. Full-mode snapshots reset
    /// this engine's state first (clearing every consulted module,
    /// dynamic clause, and operator declaration not in the parser
    /// default) and then replay the saved consults + clauses.
    /// Dynamic-only snapshots merge their clauses into the current
    /// state via <c>assertz</c>, leaving consults and operators
    /// untouched.
    ///
    /// <para>Throws <see cref="InvalidDataException"/> if the file
    /// isn't a Shumway bundle or carries no snapshot trailer (i.e.
    /// was produced by <c>shumway-link</c> / <c>shumway-compile</c>
    /// rather than <see cref="SaveState"/>).</para></summary>
    public void RestoreState(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        RestoreStateFromBundle(BundleReader.ReadFromFile(path));
    }

    /// <summary>Save-state in-memory variant of
    /// <see cref="RestoreState"/>; reads from a bundle byte array.</summary>
    public void RestoreStateFromBytes(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        RestoreStateFromBundle(BundleReader.FromBytes(data));
    }

    private void RestoreStateFromBundle(Bundle bundle)
    {
        if (bundle.Snapshot is not { } snap)
            throw new InvalidDataException(
                "RestoreState: bundle has no save-state snapshot trailer "
                + "(was it produced by shumway-link rather than SaveState?).");

        if (!snap.DynamicOnly)
        {
            // Full reset: drop every consulted module (keep only the
            // default 'user' module), every dynamic clause, the
            // static-predicate cache, the cached static link region, the
            // persistent dynamic buffer, and the consult-history log.
            // Then re-consult the prelude (the ctor's first step) and
            // replay the saved history.
            E._modules.Clear();
            E._modules[PrologEngine.DefaultModuleName] = new ModuleManifest(PrologEngine.DefaultModuleName);
            E._dynStore.ClearAllSlots();
            E.ForgetAttachedLibraries();
            E.ResetDynChains();
            E._staticPredicateCache.Clear();
            E.ClearDynamicCompiles();
            E._skipCompileMergedCache = null;   // both caches cleared
            E._precompiledStaticPredicates.Clear();
            E._staticLink = null;
            E.InvalidatePersistent();
            E._consultHistory.Clear();
            E.InstallPrelude();
            foreach (var src in snap.ConsultHistory)
                E.ConsultString(src);
        }

        // Re-assert the snapshot's dynamic clauses. In full mode this
        // restores the post-snapshot state on top of the replayed
        // consults; in dynamic-only mode it merges into the engine as-is.
        // We bypass the AppendDynamicClauseIncremental in-place path
        // (which needs a live Activation) and just bookkeep via Assertz +
        // invalidate the persistent buffer once at the end. The next
        // query rebuilds dispatch from scratch and sees every restored
        // clause through the normal trampoline path.
        bool anyRestored = false;
        foreach (var seed in snap.DynamicClauses)
        {
            foreach (var encoded in seed.EncodedClauses)
            {
                var clause = TermCodec.DecodeClause(encoded);
                E.Assertz(clause);
                anyRestored = true;
            }
        }
        if (anyRestored) E.InvalidatePersistent();
    }

}
