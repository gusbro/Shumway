using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

public sealed partial class PrologEngine
{
    // ============================================================================
    // save_state/1,2 and restore_state/1
    // ============================================================================

    /// <summary>Runs <paramref name="load"/>, which brings a module into
    /// <c>user</c> as <paramref name="directive"/> does, and records it for
    /// <see cref="SaveState"/>. What it loads is its own: the directive loads
    /// it again.</summary>
    internal void RecordingImport(Func<string> directive, Action load)
    {
        if (Consults.RecordingConsult) { load(); return; }
        string text = directive();
        int at = _consultHistory.Count;
        if (!_consultHistory.Exists(s => s.Text == text)) _consultHistory.Add(new SavedSource(text));
        try { Consults.InsideRecorded(load); }
        catch
        {
            _consultHistory.RemoveRange(at, _consultHistory.Count - at);
            throw;
        }
    }

    private static void CheckFileName(AtomTerm file)
    {
        if (!PrologPath.IsUsable(file.Name))
            throw new PrologRuntimeException("domain_error", "source_sink", (object)file);
    }

    internal string UseModuleDirectiveText(Term spec, Term? imports)
    {
        // Resolved now: the state may be restored from another directory.
        if (spec is AtomTerm file)
        {
            CheckFileName(file);
            spec = new AtomTerm(PrologPath.ToCanonical(_directory.FullPath(file.Name)));
        }
        var goal = new CompoundTerm("use_module", imports is null ? new[] { spec } : new[] { spec, imports });
        return DirectiveText(goal);
    }

    internal string LoadBundleDirectiveText(string load, string path)
        => DirectiveText(new CompoundTerm(load, new Term[]
            { new AtomTerm(PrologPath.ToCanonical(_directory.FullPath(path))) }));

    private static string DirectiveText(Term goal) => ":- " + AstTermRenderer.RenderQuoted(goal) + ".\n";

    internal Bundle BuildSnapshotBundle(bool dynamicOnly)
    {
        InstallAllPendingClauses(null);
        var dynamics = new List<SavedDynamic>();
        foreach (int fid in _dynStore.Functors)
        {
            _dynStore.TryGetClauses(fid, out var clauses);
            int count = clauses?.Count ?? 0;
            // A full state says which predicates are there with no clause: one
            // it does not name was abolished.
            if (count == 0 && (dynamicOnly || _dynStore.IsImplicitOnly(fid))) continue;
            string? owner = TryDemangleModule(fid, out string module, out int bare) ? module : null;
            var (atomId, arity) = FunctorTable.Lookup(owner is null ? fid : bare);
            string name = AtomTable.GetById(atomId)?.Name
                ?? throw new InvalidOperationException(
                    $"SaveState: functor id {fid} has no atom-table entry.");
            var encoded = new byte[count][];
            for (int i = 0; i < count; i++) encoded[i] = TermCodec.EncodeClause(clauses![i]);
            dynamics.Add(new SavedDynamic(owner, new PredicateRef(name, arity), encoded));
        }
        var snapshot = new BundleSnapshot(dynamicOnly,
            dynamicOnly ? Array.Empty<SavedSource>() : _consultHistory.ToArray(), dynamics);
        // A saved state is the state of an engine: nothing builds it again.
        return new Bundle(Array.Empty<BundleEntry>(), foreignAssemblies: null, snapshot)
        {
            Recipe = new BundleRecipe { Tool = "save_state" },
        };
    }

    internal void RestoreSnapshot(BundleSnapshot snap) => HostChange(() =>
    {
        if (snap.DynamicOnly) MergeDynamics(snap.Dynamics);
        else
        {
            var before = _liveConsultEngine is null ? null : new NamesBefore(this);
            ResetProgram();
            LoadHostBundlesAgain();
            LoadSourcesAgain(snap.Sources);
            InstallAllPendingClauses(null);
            ReplaceDynamics(snap.Dynamics);
            if (_liveConsultEngine is { } goal) ShowProgramTo(goal, before!);
        }
        InvalidatePersistent();
        if (_liveConsultEngine is { } running) ShowDatabaseTo(running);
    });

    private void ShowDatabaseTo(Activation goal)
    {
        foreach (var engine in LiveEnginesOf(goal))
        {
            EnsureLiveDynamicTrampolines(engine);
            ReconcileEngineDynamicView(engine);
        }
    }

    // The goal and the suspended ones that run its code.
    private List<Activation> LiveEnginesOf(Activation goal)
        => new(OtherLiveEnginesByTable(goal) ?? new()) { goal };

    /// <summary>What the names of each module were before a restore.</summary>
    private sealed class NamesBefore
    {
        public readonly Dictionary<string, (HashSet<int> Locals, Dictionary<int, string> Imports)> Modules = new();
        public readonly bool DynamicRules;

        public NamesBefore(PrologEngine e)
        {
            foreach (var (name, m) in e._modules)
                if (name != Prelude.ModuleName)
                    Modules[name] = (new HashSet<int>(e.CurrentLocalsOf(name)), new Dictionary<int, string>(m.Imports));
            foreach (var (fid, clauses) in e._dynStore.Slots)
                if (IsUserDynamicFid(fid) && clauses.Exists(c => c.Kind != ClauseKind.Fact)) DynamicRules = true;
        }
    }

    /// <summary>The code the goal is in calls what the names of its modules
    /// mean in the restored program, as after a load (ADR-015).</summary>
    private void ShowProgramTo(Activation goal, NamesBefore before)
    {
        var changed = new Dictionary<string, HashSet<string>>();
        foreach (var (module, (locals, imports)) in before.Modules)
        {
            if (!_modules.TryGetValue(module, out var m)) continue;
            var localsNow = CurrentLocalsOf(module);
            var fids = new HashSet<int>(localsNow);
            fids.SymmetricExceptWith(locals);
            foreach (var (fid, from) in m.Imports)
                if (!imports.TryGetValue(fid, out string? was) || was != from) fids.Add(fid);
            foreach (int fid in imports.Keys)
                if (!m.Imports.ContainsKey(fid)) fids.Add(fid);
            foreach (int fid in fids) Changed(module, fid);
            if (module != DefaultModuleName) continue;
            foreach (int fid in fids)
                foreach (string other in before.Modules.Keys)
                    if (other != module && _modules.ContainsKey(other) && SeesUserImports(other)) Changed(other, fid);
            // The code of a dynamic rule is not compiled again: what it called
            // with nothing behind it is looked up in the goal.
            if (before.DynamicRules)
                foreach (var engine in LiveEnginesOf(goal))
                    (engine.LiveConsultVisibleFids ??= new HashSet<int>()).UnionWith(localsNow);
        }
        string? error = null;
        foreach (var engine in LiveEnginesOf(goal))
        {
            RefreshImportMapLive(engine);
            if (changed.Count > 0) error ??= PatchRunningCode(engine, changed);
            error ??= RetargetRetiredChoicePoints(engine);
        }
        if (error is not null) throw new ShumwayPrologException(IsoError.SystemError(error, goal));

        void Changed(string module, int fid)
        {
            if (AtomTable.GetById(FunctorTable.Lookup(fid).AtomId)?.Name is not { } name || GeneratedNames.Is(name))
                return;
            if (!changed.TryGetValue(module, out var names)) changed[module] = names = new HashSet<string>();
            names.Add(name);
        }
    }

    /// <summary>The predicates whose code is still the one a bundle of the
    /// host brought: it comes back as it was, and a goal running it, compiled
    /// code of a bundle with no bytecode among it, goes on in it.</summary>
    private HashSet<int> CodeOfHostBundles()
    {
        var kept = new HashSet<int>();
        if (_hostBundleModules.Count == 0) return kept;
        var publics = new HashSet<int>();
        foreach (string module in _hostBundleModules)
            if (_modules.TryGetValue(module, out var m)) publics.UnionWith(m.PublicFunctors);
        var candidates = new HashSet<int>(IlPromotion.FunctorsWithCode());
        foreach (var (_, pred) in LinkedStatics()) candidates.Add(pred.FunctorId);
        foreach (int fid in candidates)
            if (!_dynStore.IsDynamic(fid) && !IlPromotion.ChangedAfter(fid, _hostBundlesLoadedAt)
                && (publics.Contains(fid)
                    || (TryDemangleModule(fid, out string module, out _) && _hostBundleModules.Contains(module))))
                kept.Add(fid);
        return kept;
    }

    // The code the running goal is in goes on: it is the entries of the
    // program's predicates that lead nowhere now. A helper is part of the body
    // it was made from, which may be running.
    private void UnlinkProgramLive(Activation goal, HashSet<int> kept)
    {
        var engines = LiveEnginesOf(goal);
        foreach (var (_, pred) in new List<KeyValuePair<int, Shumway.Compiler.Wam.CompiledPredicate>>(LinkedStatics()))
        {
            int fid = pred.FunctorId;
            if (kept.Contains(fid) || _preludeFunctors.Contains(fid)
                || AtomTable.GetById(FunctorTable.Lookup(fid).AtomId)?.Name is not { } name
                || name.StartsWith(Prelude.ModuleName + "$", StringComparison.Ordinal)
                || GeneratedNames.Is(name))
                continue;
            foreach (var engine in engines) UnlinkStaticLive(engine, fid);
        }
    }

    // Without their initialization goals, which are the program's start.
    private void LoadHostBundlesAgain()
    {
        foreach (var (bundle, path, hasPrelude) in _hostBundles)
        {
            LoadBundleLinkingLive(() => LoadBundleCore(
                bundle ?? BundleReader.ReadFromFile(path!),
                bundle is null ? System.IO.Path.GetDirectoryName(path) : path,
                deferredInitialization: new()));
            if (hasPrelude) MarkModuleNonDebuggable(Prelude.ModuleName);
        }
        _hostBundlesLoadedAt = IlPromotion.StaticEpoch;
    }

    private void LoadSourcesAgain(IReadOnlyList<SavedSource> sources)
    {
        var outer = _sourcesInMemory;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (int i = 0; i < sources.Count;)
            {
                // A source with what it loaded: a file loaded twice may have
                // had another text each time.
                int next = i + 1;
                while (next < sources.Count && sources[next].Nested) next++;
                var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int k = i; k < next; k++)
                    if (sources[k].Path is { } path)
                    {
                        texts[path] = sources[k].Text;
                        paths.Add(path);
                    }
                _sourcesInMemory = texts;
                LoadAgain(sources[i]);
                i = next;
            }
        }
        finally { _sourcesInMemory = outer; }
        // The engine holds the text that was saved, whatever is on disk now.
        foreach (string path in paths) NoteFileMayDiffer(path);
    }

    private static int SnapshotKey(SavedDynamic seed)
    {
        int bare = FunctorTable.Intern(
            AtomTable.Intern(seed.Indicator.Name, permanent: true).Id, seed.Indicator.Arity);
        return seed.Owner is null ? bare : MangleFunctor(seed.Owner, bare);
    }

    private void MergeDynamics(IReadOnlyList<SavedDynamic> seeds)
    {
        foreach (var seed in seeds)
        {
            int fid = SnapshotKey(seed);
            if (IsThePreludesData(fid)) continue;
            NameModule(seed.Owner);
            foreach (var encoded in seed.EncodedClauses) Assertz(TermCodec.DecodeClause(encoded), fid);
        }
    }

    // The database is the saved one: what the sources gave again stays only
    // where the saved state has it.
    private void ReplaceDynamics(IReadOnlyList<SavedDynamic> seeds)
    {
        var saved = new HashSet<int>();
        foreach (var seed in seeds)
        {
            int fid = SnapshotKey(seed);
            saved.Add(fid);
            NameModule(seed.Owner);
            // The clause the source gave, when it is the saved one: a reload
            // of the source withdraws it by identity.
            Dictionary<string, Queue<Clause>>? given = null;
            if (_dynStore.TryGetClauses(fid, out var now) && now.Count > 0)
            {
                given = new Dictionary<string, Queue<Clause>>(StringComparer.Ordinal);
                foreach (var c in now)
                {
                    string code = Convert.ToBase64String(TermCodec.EncodeClause(c));
                    if (!given.TryGetValue(code, out var same)) given[code] = same = new Queue<Clause>();
                    same.Enqueue(c);
                }
            }
            var clauses = new List<Clause>(seed.EncodedClauses.Count);
            foreach (var encoded in seed.EncodedClauses)
                clauses.Add(given is not null
                    && given.TryGetValue(Convert.ToBase64String(encoded), out var same) && same.Count > 0
                    ? same.Dequeue() : TermCodec.DecodeClause(encoded));
            EnsureDynamic(fid);
            // As the sources gave it: the compiled code it came with stays.
            if (now is not null && SameClauses(now, clauses)) continue;
            _dynStore[fid] = clauses;
            InvalidateDynamicCache(fid);
        }
        foreach (int fid in new List<int>(_dynStore.Functors))
            if (!saved.Contains(fid) && !_dynStore.IsImplicitOnly(fid)) AbolishDynamic(fid);
    }

    private static bool SameClauses(List<Clause> a, List<Clause> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (!ReferenceEquals(a[i], b[i])) return false;
        return true;
    }

    // What the prelude keeps for itself (its tables among it), which a merge
    // leaves as this engine has it. A hook it declares is the program's.
    private bool IsThePreludesData(int fid)
        => _preludeFunctors.Contains(fid)
           || (!IsUserDynamicFid(fid)
               && _dynamicDeclaringModule.TryGetValue(fid, out string? by) && by == Prelude.ModuleName);

    private void NameModule(string? module)
    {
        if (module is not null && !_modules.ContainsKey(module)) CreateModuleByName(module);
    }

    /// <summary>Drops the program: every module, clause, operator and library,
    /// and what was derived from them. What the host set stays: flags, search
    /// path, streams, foreign predicates.</summary>
    private void ResetProgram()
    {
        var kept = CodeOfHostBundles();
        if (_liveConsultEngine is { } running) UnlinkProgramLive(running, kept);
        var dynamicsBefore = new List<int>(_dynStore.Functors);
        var had = new HashSet<int>(StaticHeadFunctors());
        had.UnionWith(_dynStore.Functors);
        had.UnionWith(IlPromotion.FunctorsWithCode());
        had.ExceptWith(kept);
        foreach (int fid in had)
        {
            IlPromotion.EvictDelegate(fid, mutation: false, load: true);
            IlPromotion.Wasm?.OnMutated(fid);
            ClearLiveIlSlots(fid);
            IlPromotion.StaticClausesChanged(fid);
        }

        _modules.Clear();
        _modules[DefaultModuleName] = new ModuleManifest(DefaultModuleName);
        _dynStore.Reset();
        ForgetAttachedLibraries();
        ResetDynChains();
        DropStaticClauseCaches();
        _staticPredicateCache.Clear();
        ClearDynamicCompiles();
        _skipCompileMergedCache = null;
        _precompiledStaticPredicates.Clear();
        _precompiledModules.Clear();
        _precompiledModuleLocals.Clear();
        _precompiledFloatPool.Clear();
        _precompiledClauseCache.Clear();
        _regionMemberAliases.Clear();
        _moduleTransformCache.Clear();
        _moduleRuleTransformKeys.Clear();
        _unfoldedCallers.Clear();
        _ownedDynamicContexts.Clear();
        _assertContexts.Clear();
        ResetTables();
        SingleSidedDynamics.Clear();
        _staticLink = null;
        InvalidatePersistent();

        _operators.Reset();
        _moduleOpLayers.Clear();
        _moduleExportedOps.Clear();
        _moduleOperators.Clear();
        _moduleFlags.Clear();

        _consultHistory.Clear();
        _consultedPaths.Clear();
        _loadStamps.Clear();
        _moduleSourceFile.Clear();
        _libraryModuleByPath.Clear();
        _modulesFromBundles.Clear();
        _bareLibraryModules.Clear();
        _loadedEngineLibraries.Clear();
        _loadedCompatLibraries.Clear();
        _swiShimLoaded = false;
        _scryerShimLoaded = false;
        _treallaShimLoaded = false;
        _bareLibraryAliases = null;
        _bareLibraryAliasOwners = null;
        _foreignClauses.Clear();
        _multifileClauses.Clear();
        _dynamicDeclaringModule.Clear();
        _dynamicSeedModule.Clear();
        _dynamicRewriteCache.Clear();
        _dynamicHelperContext.Clear();
        _declaredEmptyFids.Clear();
        _liveDeclaredDynamics.Clear();
        _mutatedDynamicFids.Clear();
        _redefinedFunctors.Clear();
        _preludeFunctors.Clear();
        _libraryFunctors.Clear();
        _userBareCalls.Clear();
        _publicOwners = null;
        _nonDebuggableFunctors.Clear();
        _nonDebuggableModules.Clear();
        _metaPredicateTemplates.Clear();
        _metaPredicateDeclarers.Clear();
        _metaArgSpecCache.Clear();
        SeedControlMetaTemplates();

        // The goal has the engine's own code already.
        var goal = _liveConsultEngine;
        _liveConsultEngine = null;
        try
        {
            InvalidatePersistent();
            // A linked program may bring the prelude it runs.
            if (_hostBundles.Exists(h => h.HasPrelude)) SeedMetaTemplatesFromSource(Prelude.Source);
            else InstallPrelude();
        }
        finally { _liveConsultEngine = goal; }
        // The goal's code still leads to these.
        if (goal is not null)
            foreach (int fid in dynamicsBefore)
                if (!_dynStore.IsDynamic(fid)) _dynStore.Abolished.Add(fid);
    }
}
