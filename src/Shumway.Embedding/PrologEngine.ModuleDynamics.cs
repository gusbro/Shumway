using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public sealed partial class PrologEngine
{
    // ADR-038 (amendment): a dynamic predicate of an export-qualified module
    // compiled with arity_compat off belongs to that module. The store stays
    // one flat table keyed by functor id; the module's dynamics are keyed by
    // their mangled name, Module$p, as its statics are. The clauses in the
    // store keep their bare heads, as a manifest keeps a module's static
    // clauses: the mangling happens when the predicate compiles.

    /// <summary>True when <paramref name="module"/> is loaded and owns its
    /// dynamics (<see cref="ModuleManifest.OwnsDynamics"/>).</summary>
    internal bool ModuleOwnsDynamics(string? module)
        => module is not null && _modules.TryGetValue(module, out var m) && m.OwnsDynamics;

    /// <summary>The module and bare functor of a <c>Module$name</c> functor
    /// whose module is loaded; false for any other functor.</summary>
    internal bool TryDemangleModule(int fid, out string module, out int bareFid)
    {
        module = "";
        bareFid = fid;
        if (!ModuleQualify.TryDemangle(fid, out int moduleAtom, out int bare)) return false;
        string? name = AtomTable.GetById(moduleAtom)?.Name;
        if (name is null || !_modules.ContainsKey(name)) return false;
        module = name;
        bareFid = bare;
        return true;
    }

    /// <inheritdoc/>
    string? IModuleNames.ModuleOfPredicate(int functorId, out int bareFunctorId, out bool loaded)
    {
        loaded = true;
        bareFunctorId = functorId;
        if (!ModuleQualify.TryDemangle(functorId, out int moduleAtom, out int bare))
            return IsSystemsOwn(functorId) ? null : DefaultModuleName;
        bareFunctorId = bare;
        string module = AtomTable.GetById(moduleAtom)?.Name ?? "";
        loaded = _modules.TryGetValue(module, out var m);
        return loaded && !m!.IsExportQualified ? DefaultModuleName : module;
    }

    /// <inheritdoc/>
    object IModuleNames.GoalAsWritten(object goal)
    {
        if (goal is not Term root) return goal;
        // Each compound open on the way down: its arguments once one of them
        // changed, and the one being rewritten. No C# frame per level: the
        // term is the program's, as deep as it built it.
        var open = new List<(CompoundTerm Node, Term[]? Args, int Index)>();
        Term cur = root;
        while (true)
        {
            while (cur is CompoundTerm c)
            {
                if (c.Functor == ModuleRewrite.MqualFunctor && c.Args.Length == 2) { cur = c.Args[1]; continue; }
                if (c.Args.Length == 0) break;
                open.Add((c, null, 0));
                cur = c.Args[0];
            }
            Term done = cur is AtomTerm a && WrittenName(a.Name) is { } bare ? new AtomTerm(bare) : cur;
            while (true)
            {
                if (open.Count == 0) return done;
                var (node, args, index) = open[^1];
                if (!ReferenceEquals(done, node.Args[index]))
                {
                    args ??= (Term[])node.Args.Clone();
                    args[index] = done;
                }
                if (++index < node.Args.Length)
                {
                    open[^1] = (node, args, index);
                    cur = node.Args[index];
                    break;
                }
                open.RemoveAt(open.Count - 1);
                string? name = WrittenName(node.Functor);
                done = args is null && name is null
                    ? node
                    : new CompoundTerm(name ?? node.Functor, args ?? node.Args) { Position = node.Position };
            }
        }
    }

    // The name a predicate of a loaded module has in its text, when
    // <paramref name="stored"/> is the one it is stored under; else null.
    private string? WrittenName(string stored)
    {
        int at = stored.IndexOf('$');
        return at > 0 && at < stored.Length - 1 && _modules.ContainsKey(stored.Substring(0, at))
            ? stored.Substring(at + 1) : null;
    }

    // A builtin or a predicate of the prelude, and no public the program put
    // in its place.
    private bool IsSystemsOwn(int fid)
    {
        if (Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _)) return true;
        if (!_modules.TryGetValue(Prelude.ModuleName, out var prelude) || !prelude.PublicFunctors.Contains(fid))
            return false;
        foreach (var (name, m) in _modules)
            if (name != Prelude.ModuleName && m.PublicFunctors.Contains(fid)) return false;
        return true;
    }

    internal static int MangleFunctor(string module, int bareFid)
    {
        var (atomId, arity) = FunctorTable.Lookup(bareFid);
        return ModuleQualify.Mangle(AtomTable.Intern(module, permanent: true).Id, atomId, arity);
    }

    /// <summary>The store key a database operation written in
    /// <paramref name="module"/> (null: the global module) reaches by the
    /// bare functor: an import's source predicate when the source owns its
    /// dynamics (an exported dynamic is one predicate), the module's own
    /// <c>Module$p</c> when the module owns its dynamics, the bare functor
    /// otherwise. A module named for the first time here is created when
    /// <paramref name="create"/>; else it holds nothing, and the key is
    /// -1, which no store entry has.</summary>
    internal int DatabaseFunctorFor(string? module, int bareFid, bool create = true)
        => DatabaseKeyOf(module, bareFid, create);

    private int DatabaseKeyOf(string? module, int bareFid, bool create)
    {
        module ??= DefaultModuleName;
        if (!_modules.TryGetValue(module, out var m))
        {
            if (!create) return -1;
            m = CreateModuleByName(module);
        }
        if (ViewImportSource(module, bareFid) is { } src)
            return ModuleOwnsDynamics(src) ? MangleFunctor(src, bareFid) : bareFid;
        if (!m.OwnsDynamics) return bareFid;
        int own = MangleFunctor(module, bareFid);
        if (_dynStore.IsDynamic(own)) return own;
        // A static of the module: the modify guards refuse it under its own
        // name. A public dynamic of the legacy world is what a bare call
        // reaches, so a database operation reaches it too.
        if (GetModuleMangledSet(module, m).Contains(bareFid)) return own;
        if (_dynStore.IsDynamic(bareFid) && IsVisibleGlobalFunctor(bareFid)) return bareFid;
        return own;
    }

    /// <summary>A clause body whose goals resolve in <paramref name="module"/>
    /// wherever the clause compiles (ADR-055): for a clause asserted with a
    /// qualified head from another context.</summary>
    internal Shumway.Compiler.Ast.Term QualifyBodyIn(Shumway.Compiler.Ast.Term body, string module)
        => Consults.QualifyBody(body, module);

    /// <summary>A module that exists only because something named it:
    /// <c>assertz(z:q(1))</c> (ADR-038, amendment) or a clause head
    /// <c>z:q(1).</c> (ADR-055). It is of the modern world.</summary>
    internal ModuleManifest CreateModuleByName(string module)
    {
        var m = new ModuleManifest(module)
        {
            IsExportQualified = true,
            OwnsDynamics = !_flags.ArityCompat,
            NamedOnly = true,
        };
        _modules[module] = m;
        _staticHeadFunctorsCache = null;
        InvalidatePersistent();
        return m;
    }

    /// <summary>What a module sees of the global namespace under a bare name
    /// (ADR-038 section 1 step 3): the prelude, the libraries loaded into the
    /// global module, the global hooks, the builtins and the <c>:- public</c>
    /// predicates. A call to anything else resolves in the module.</summary>
    internal bool IsVisibleGlobalFunctor(int fid)
    {
        if (_preludeFunctors.Contains(fid) || _libraryFunctors.Contains(fid)) return true;
        if (IsGlobalHookFunctor(fid)) return true;
        if (Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _)) return true;
        foreach (var m in _modules.Values)
            if (m.PublicFunctors.Contains(fid)) return true;
        return false;
    }

    /// <summary>Whether a call in <paramref name="module"/> to
    /// <paramref name="fid"/>, a name the module does not define, reaches a
    /// predicate elsewhere: one the module imports, a library's (its bare name
    /// included), a builtin a program may redefine, another module's public
    /// one.</summary>
    internal bool ResolvesOutsideModule(string module, int fid)
        => ViewImportSource(module, fid) is not null || ResolvesGlobally(module, fid);

    /// <summary>The same, leaving out what the module imports.</summary>
    internal bool ResolvesGlobally(string module, int fid)
    {
        if (_preludeFunctors.Contains(fid) || _libraryFunctors.Contains(fid)) return true;
        if (BareLibraryAliases() is { } aliases && aliases.ContainsKey(fid)) return true;
        if (Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _)) return true;
        foreach (var (name, other) in _modules)
            if (name != module && other.PublicFunctors.Contains(fid)) return true;
        return false;
    }

    /// <summary>ADR-015 (amendment of 2026-12-03): the names <c>user</c>'s
    /// code calls bare, as its compiles found them. Only grows: a name left
    /// here costs a load that defines it one look for callers.</summary>
    internal readonly HashSet<int> _userBareCalls = new();

    internal HashSet<int>? BareCallsOf(string module) => module == DefaultModuleName ? _userBareCalls : null;

    /// <summary>A rewrite context for the clauses of <paramref name="module"/>:
    /// the global dynamic set, the meta-argument specs and, for a module that
    /// owns its dynamics, the view of the global namespace it resolves
    /// unknown names against.</summary>
    /// <param name="scopesOperators">Whether the module's text is under
    /// <c>:- module/2</c>; when not given, what the loaded module says.</param>
    internal ModuleRewrite.Context NewRewriteContext(string module, HashSet<int> locals,
        IReadOnlyDictionary<int, string> imports, bool ownsDynamics,
        bool qualifiedResolver = false, bool? scopesOperators = null, Func<int, bool>? alsoLocal = null)
        => new ModuleRewrite.Context(module, locals, _dynStore.Functors, imports)
        {
            AlsoLocal = alsoLocal,
            UserImports = SeesUserImports(module) ? UserImportTable() : null,
            ImplicitDynamics = _dynStore.ImplicitOnly,
            BareCalls = BareCallsOf(module),
            ScopesOperators = scopesOperators ?? IsExportQualifiedModule(module),
            OwnsDynamics = ownsDynamics,
            DefinesIsoNames = _flags.ArityCompat,
            IsVisibleGlobal = ownsDynamics ? IsVisibleGlobalFunctor : null,
            SourceOwnsDynamics = ownsDynamics ? ModuleOwnsDynamics : null,
            // Live: a predicate asserted into the module after this context
            // was made is its own from then on.
            IsOwnDynamic = ownsDynamics ? fid => _dynStore.IsDynamic(MangleFunctor(module, fid)) : null,
            MetaArgSpec = MetaArgSpec,
            QualifiedStaticResolver = qualifiedResolver ? ResolveQualifiedStatic : null,
        };

    /// <summary>Whether <paramref name="module"/> is loaded and was declared
    /// with <c>:- module/2</c>.</summary>
    internal bool IsExportQualifiedModule(string module)
        => _modules.TryGetValue(module, out var m) && m.IsExportQualified;

    private readonly Dictionary<string, ModuleRewrite.Context> _ownedDynamicContexts = new();

    // Per engine, not on the manifest: an index is built and extended by
    // the engine whose loads change the list.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ModuleManifest, ManifestHeads>
        _manifestHeads = new();

    /// <summary>The static clauses of <paramref name="m"/> by the predicate
    /// each defines.</summary>
    internal ManifestHeads HeadsOf(ModuleManifest m)
        => _manifestHeads.GetValue(m, static manifest => new ManifestHeads(manifest.Clauses));

    /// <summary>The clause list of <paramref name="m"/> changed otherwise
    /// than by an append: a clause removed, replaced or inserted.</summary>
    internal void StaticClausesEdited(ModuleManifest m)
    {
        TablesSeeProgramChange();
        StaticClauseEdits++;
        if (_manifestHeads.TryGetValue(m, out var heads)) heads.Drop();
    }

    /// <summary>Counts <see cref="StaticClausesEdited"/>: the same before and
    /// after, a load removed and replaced no static clause.</summary>
    internal long StaticClauseEdits;

    // Each module's locals with the clauses they were taken from: the list,
    // its length, its last clause, and the counts of its publics and of a
    // bundle's locals.
    private readonly Dictionary<string, (List<Clause> Clauses, int Count, Clause? Last, int Publics,
        int Bundle, HashSet<int> Locals)> _localsByManifest = new();

    /// <summary>The locals a call in the clauses of <paramref name="module"/>
    /// resolves against, as the setup's rewrite takes them: the module's heads
    /// but its publics and the global hooks, and a bundle's locals. The set the
    /// setup used while the module's clauses are the ones it saw; after a load
    /// in the running query, the set of the clauses as they are.</summary>
    internal HashSet<int> CurrentLocalsOf(string module)
    {
        if (!_modules.TryGetValue(module, out var m)) return EmptyLocalsSentinel;
        var clauses = m.Clauses;
        int count = clauses.Count;
        Clause? last = count > 0 ? clauses[count - 1] : null;
        int bundle = _precompiledModuleLocals.TryGetValue(module, out var bundleLocals) ? bundleLocals.Count : 0;
        if (_localsByManifest.TryGetValue(module, out var e) && ReferenceEquals(e.Clauses, clauses)
            && e.Count == count && ReferenceEquals(e.Last, last)
            && e.Publics == m.PublicFunctors.Count && e.Bundle == bundle)
            return e.Locals;
        // From the index of heads, which follows a load's append: the
        // module's predicates are read, not its clauses.
        var heads = HeadsOf(m).Heads;
        LocalsHeadReads += heads.Count;
        var locals = new HashSet<int>();
        foreach (int head in heads)
            if (!m.PublicFunctors.Contains(head) && !IsGlobalHookFunctor(head)) locals.Add(head);
        if (bundleLocals is not null) locals.UnionWith(bundleLocals);
        _localsByManifest[module] = (clauses, count, last, m.PublicFunctors.Count, bundle, locals);
        return locals;
    }

    /// <summary>Predicates or clauses read to take a module's locals. For tests.</summary>
    internal long LocalsHeadReads;

    /// <summary>The setup rewrote <paramref name="module"/> with
    /// <paramref name="locals"/>: they are the module's while its clauses
    /// stay as they are.</summary>
    internal void NoteSetupLocals(string module, ModuleManifest m, HashSet<int> locals)
    {
        var clauses = m.Clauses;
        int count = clauses.Count;
        int bundle = _precompiledModuleLocals.TryGetValue(module, out var bundleLocals) ? bundleLocals.Count : 0;
        _localsByManifest[module] = (clauses, count, count > 0 ? clauses[count - 1] : null,
            m.PublicFunctors.Count, bundle, locals);
    }

    /// <summary>A load changed the clauses of <paramref name="module"/>: its
    /// locals are taken from them again when next asked.</summary>
    internal void ForgetCurrentLocals(string module) => _localsByManifest.Remove(module);

    /// <summary>The dynamic predicates a load of <paramref name="module"/>'s
    /// file declared go, with their clauses: its file is being loaded again
    /// and declares the ones it has now. A multifile one stays, with what
    /// other sources gave it, and so does one only an assert made.</summary>
    internal void DropDeclaredDynamicsOf(string module)
    {
        if (!_modules.ContainsKey(module)) return;
        List<int>? keys = null;
        foreach (var (key, declarer) in _dynamicDeclaringModule)
            if (declarer == module && !IsMultifileFunctor(key)
                && TryDemangleModule(key, out string owner, out _) && owner == module)
                (keys ??= new List<int>()).Add(key);
        if (keys is null) return;
        foreach (int key in keys)
        {
            _dynamicDeclaringModule.Remove(key);
            if (_liveConsultEngine is { } live) AbolishDynamic(live, key);
            else AbolishDynamic(key);
        }
    }

    /// <summary>The module whose context the setup rewrites the clauses of
    /// dynamic predicate <paramref name="fid"/> in: the modern module that
    /// owns it, else the legacy module that seeded it, else user.</summary>
    internal string DynamicContextModule(int fid)
    {
        if (TryDemangleModule(fid, out string module, out _) && _modules[module].OwnsDynamics) return module;
        return _dynamicSeedModule.TryGetValue(fid, out var seed) ? seed : DefaultModuleName;
    }

    private readonly Dictionary<string, ModuleRewrite.Context> _assertContexts = new();

    /// <summary>The context a clause asserted into dynamic predicate
    /// <paramref name="fid"/> compiles in: the one the setup rewrites the
    /// predicate's clauses in, with the module's locals as they are now. A
    /// load in the running query may have made local a name the last setup
    /// resolved elsewhere.</summary>
    internal ModuleRewrite.Context AssertContextFor(int fid)
    {
        if (OwnedDynamicContextFor(fid) is { } owned) return owned;
        string module = DynamicContextModule(fid);
        var locals = CurrentLocalsOf(module);
        var imports = ImportsOf(module);
        if (_assertContexts.TryGetValue(module, out var ctx)
            && ReferenceEquals(ctx.LocalFunctors, locals) && ReferenceEquals(ctx.Imports, imports))
            return ctx;
        ctx = module == DefaultModuleName
            ? new ModuleRewrite.Context(DefaultModuleName, locals, _dynStore.Functors, imports)
                { BareCalls = _userBareCalls, ImplicitDynamics = _dynStore.ImplicitOnly }
            : new ModuleRewrite.Context(module, locals, _dynStore.Functors, imports)
            {
                UserImports = SeesUserImports(module) ? UserImportTable() : null,
                ImplicitDynamics = _dynStore.ImplicitOnly,
                MetaArgSpec = MetaArgSpec,
                ScopesOperators = IsExportQualifiedModule(module),
            };
        _assertContexts[module] = ctx;
        return ctx;
    }

    /// <summary>The context the clauses of a modern module's dynamic predicate
    /// compile in, or null when <paramref name="fid"/> is not one: the
    /// module's own, with the locals its static transform uses, so a clause
    /// asserted into the module reaches its private predicates. One per
    /// module while its locals and imports stand.</summary>
    internal ModuleRewrite.Context? OwnedDynamicContextFor(int fid)
    {
        if (!TryDemangleModule(fid, out string module, out _)) return null;
        var m = _modules[module];
        if (!m.OwnsDynamics) return null;
        // The setup's rewrite of the module, as its clauses are now.
        HashSet<int> locals = _moduleTransformCache.ContainsKey(module)
            ? CurrentLocalsOf(module)
            : GetModuleMangledSet(module, m);
        if (_ownedDynamicContexts.TryGetValue(module, out var ctx)
            && ReferenceEquals(ctx.LocalFunctors, locals)
            && ReferenceEquals(ctx.Imports, m.Imports))
            return ctx;
        ctx = NewRewriteContext(module, locals, m.Imports, ownsDynamics: true, qualifiedResolver: true);
        _ownedDynamicContexts[module] = ctx;
        return ctx;
    }

    /// <summary>The bare functors of the dynamic predicates a modern module
    /// owns: the store's keys under its name, the implicit marks aside.</summary>
    internal IEnumerable<int> OwnDynamicFunctorsOf(string module)
    {
        int moduleAtom = AtomTable.Intern(module, permanent: true).Id;
        foreach (int fid in _dynStore.Functors)
        {
            if (_dynStore.IsImplicitOnly(fid)) continue;
            if (!ModuleQualify.TryDemangle(fid, out int mAtom, out int bare) || mAtom != moduleAtom) continue;
            yield return bare;
        }
    }

    /// <summary>True when a modern module owns the dynamic predicate
    /// <paramref name="bareFid"/>: declared, routed from its source or
    /// asserted into it.</summary>
    internal bool ModuleOwnsDynamicFunctor(string module, int bareFid)
    {
        if (!ModuleOwnsDynamics(module)) return false;
        int own = MangleFunctor(module, bareFid);
        return _dynStore.IsDynamic(own) && !_dynStore.IsImplicitOnly(own);
    }

    /// <summary>ADR-038 (amendment) point 7: a call compiled in a modern
    /// module to a name it could not resolve carries <c>Module$name</c>; when
    /// the address map has no such predicate at run time, the module's
    /// imports and then the global view are tried. The linked address, or
    /// -1.</summary>
    internal int ResolveModuleFallback(Activation engine, int fid)
    {
        int address = ResolveModuleName(engine, fid);
        return address >= 0 ? address : ResolveBuiltinName(engine, fid);
    }

    // A predicate the host registered, called from code compiled where it was
    // not (a bundle's). The link of bytecode turns such a call into the
    // builtin's; compiled code asks here for an address to go to.
    private int ResolveBuiltinName(Activation engine, int fid)
    {
        if (engine.CurrentFunctorAddresses is not { } map) return -1;
        if (map.TryGetValue(fid, out int linked) && !CallTarget.IsUnresolved(linked)
            && linked < engine.ProgramLength && engine.CurrentProgram![linked] == (byte)Opcode.ExecuteBuiltin)
            return linked;
        int bare = TryDemangleModule(fid, out string module, out int inModule) && _modules[module].OwnsDynamics
            ? inModule : fid;
        if (!Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(bare, out int builtin)) return -1;
        var code = new byte[5];
        code[0] = (byte)Opcode.ExecuteBuiltin;
        BytecodeIO.WriteInt32(code, 1, builtin);
        LinkLoadedPredicatesLive(engine, new[]
        {
            new Shumway.Compiler.Wam.CompiledPredicate(code, fid, FunctorTable.Lookup(fid).Arity, clauseCount: 1,
                Array.Empty<Shumway.Compiler.Wam.CallSite>(), Array.Empty<int>()),
        });
        return map.TryGetValue(fid, out int addr) && !CallTarget.IsUnresolved(addr) ? addr : -1;
    }

    private int ResolveModuleName(Activation engine, int fid)
    {
        if (engine.CurrentFunctorAddresses is not { } map) return -1;
        if (!TryDemangleModule(fid, out string module, out int bare))
            return ResolveThroughUserImports(engine, map, fid);
        var m = _modules[module];
        // The module's own predicate, linked after the call was compiled.
        // The name carries the module: only the module's code asks for it.
        if (map.TryGetValue(fid, out int own) && !CallTarget.IsUnresolved(own) && !IsUnlinkedEntry(engine, own))
        {
            Activation.CountModuleFallbackResolution();
            return own;
        }
        if (!m.OwnsDynamics) return -1;
        if (ViewImportSource(module, bare) is { } src)
        {
            int target = ModuleOwnsDynamics(src) || !_dynStore.IsDynamic(bare)
                ? MangleFunctor(src, bare) : bare;
            if (map.TryGetValue(target, out int addr) && !CallTarget.IsUnresolved(addr)
                && !IsUnlinkedEntry(engine, addr))
            {
                Activation.CountModuleFallbackResolution();
                return addr;
            }
        }
        if (IsVisibleGlobalFunctor(bare)
            && map.TryGetValue(bare, out int global) && !CallTarget.IsUnresolved(global)
            && !IsUnlinkedEntry(engine, global))
        {
            Activation.CountModuleFallbackResolution();
            return global;
        }
        return -1;
    }

    /// <summary>ADR-038 (fifth amendment) point 2: a bare call with nothing
    /// linked behind it, from code compiled without <c>user</c>'s imports (a
    /// <c>.shmo</c>, a bundle's code, code compiled before the import),
    /// resolved through them. The linked address, or -1.</summary>
    private int ResolveThroughUserImports(Activation engine, IReadOnlyDictionary<int, int> map, int fid)
    {
        if (!UserImportTable().TryGetValue(fid, out string? src)) return -1;
        int target = ModuleOwnsDynamics(src) || !_dynStore.IsDynamic(fid) ? MangleFunctor(src, fid) : fid;
        if (target == fid || !map.TryGetValue(target, out int addr) || CallTarget.IsUnresolved(addr)
            || IsUnlinkedEntry(engine, addr))
            return -1;
        Activation.CountModuleFallbackResolution();
        return addr;
    }
}
