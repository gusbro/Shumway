using Shumway.Compiler.Ast;

namespace Shumway.Embedding;

/// <summary>ADR-056, in a link: the <c>meta_predicate</c> declarations of
/// every module the link sees. A file compiled apart knows its own and the
/// prelude's, so what it hands to another module's meta-predicate went without
/// its module; the link compiles it again with the declarations it calls
/// into. And, for the modules that own their dynamics (ADR-038), what the
/// global namespace holds: a name it does not is the module's own.</summary>
internal sealed class LinkMetaTemplates
{
    private readonly HashSet<int> _visible = new();
    private readonly List<Func<PredicateRef, bool>> _offered = new();

    /// <summary>Adds predicates every module reaches by their bare names.</summary>
    public void AddVisible(IEnumerable<PredicateRef> predicates)
    {
        foreach (var p in predicates) _visible.Add(Fid(p));
    }

    /// <summary>The same, by asking.</summary>
    public void AddVisible(Func<PredicateRef, bool> offered) => _offered.Add(offered);

    /// <summary>As <see cref="PrologEngine.IsVisibleGlobalFunctor"/> answers in
    /// an engine that has the program loaded.</summary>
    public bool IsVisibleGlobal(int fid)
    {
        if (_visible.Contains(fid) || PrologEngine.IsGlobalHookFunctor(fid)) return true;
        var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
        var p = new PredicateRef(Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "", arity);
        if (ShmoLinker.IsSystemPredicate(p)) return true;
        foreach (var offered in _offered)
            if (offered(p)) return true;
        return false;
    }

    /// <summary>Whether <paramref name="obj"/>, compiled apart, calls a name
    /// that is its own though it does not define it: its compile left the name
    /// bare, and a predicate of another file would answer.</summary>
    public bool HasOwnUnknown(ShmoObject obj, IReadOnlyList<ShmoImportEntry> imports)
    {
        if (!obj.IsExportQualified || obj.ArityCompat || obj.KnewItsCallees) return false;
        var known = new HashSet<PredicateRef>();
        foreach (var d in obj.Defined) known.Add(d.Indicator);
        foreach (var i in imports) known.Add(i.Pred);
        foreach (var edges in obj.CallGraph.Values)
            foreach (var edge in edges)
                if (known.Add(edge.Target) && !edge.Target.Name.StartsWith('$') && !IsVisibleGlobal(Fid(edge.Target)))
                    return true;
        return false;
    }

    // user's private predicates: what the files without :- module/2 keep to
    // themselves, by the module the link names after the file; null for a
    // name that is global, or that two files have.
    private readonly Dictionary<int, string?> _ofUser = new();

    /// <summary>Adds what a file without <c>:- module/2</c> defines and does
    /// not make public.</summary>
    public void AddUsers(ShmoObject obj)
    {
        if (obj.IsExportQualified && !obj.ArityCompat) return;
        foreach (var d in obj.Defined)
        {
            int fid = Fid(d.Indicator);
            bool only = d.Visibility == PredicateVisibility.Local && !_ofUser.ContainsKey(fid);
            _ofUser[fid] = only ? obj.ModuleName : null;
        }
    }

    /// <summary>The name a goal written <c>user:p(...)</c> has in the linked
    /// program, or null to leave it to the run.</summary>
    public string? ResolveUser(string module, string name, int arity)
    {
        if (module != PrologEngine.DefaultModuleName) return null;
        int fid = Fid(new PredicateRef(name, arity));
        return !_visible.Contains(fid) && _ofUser.TryGetValue(fid, out string? file) && file is not null
            ? file + "$" + name : null;
    }

    /// <summary>Whether <paramref name="obj"/> has a goal
    /// <see cref="ResolveUser"/> names.</summary>
    public bool CallsUsers(ShmoObject obj)
    {
        foreach (var q in obj.QualifiedRefs)
            if (ResolveUser(q.Module, q.Name, q.Arity) is not null) return true;
        return false;
    }

    private readonly Dictionary<string, Dictionary<int, Term>> _byModule = new(StringComparer.Ordinal);
    // The module of each public one, which any module calls by its bare name.
    private readonly Dictionary<int, string> _publics = new();

    public void Add(string module, bool exportQualified, IReadOnlyList<ShmoDefinedPredicate> defined,
        IReadOnlyList<Term> templates)
    {
        if (templates.Count == 0 || module == Prelude.ModuleName || _byModule.ContainsKey(module)) return;
        var own = new Dictionary<int, Term>();
        foreach (Term t in templates) ModuleRewrite.RecordMetaTemplate(own, t);
        _byModule[module] = own;
        if (exportQualified) return;
        foreach (var d in defined)
            if (d.Visibility == PredicateVisibility.Public && own.ContainsKey(Fid(d.Indicator)))
                _publics.TryAdd(Fid(d.Indicator), module);
    }

    public void Add(ShmoObject obj)
        => Add(obj.ModuleName, obj.IsExportQualified, obj.Defined, obj.MetaPredicates);

    /// <summary>Whether a clause of <paramref name="clauses"/>, of a module with
    /// <paramref name="imports"/>, names a meta-predicate of another module: the
    /// module's compile did not know its declaration. The clauses are not asked
    /// for when the module sees none.</summary>
    public bool CalledFrom(string module, IReadOnlyList<ShmoImportEntry> imports,
        Func<IReadOnlyList<Clause>> clauses)
    {
        if (_byModule.Count == 0) return false;
        var foreign = new HashSet<int>();
        foreach (var imp in imports)
            if (_byModule.TryGetValue(imp.Source, out var theirs) && theirs.ContainsKey(Fid(imp.Pred)))
                foreign.Add(Fid(imp.Pred));
        foreach (var (fid, owner) in _publics)
            if (owner != module) foreign.Add(fid);
        if (foreign.Count == 0) return false;
        foreach (var c in clauses())
            if (Names(c.Term, foreign)) return true;
        return false;
    }

    private static bool Names(Term clause, HashSet<int> foreign)
    {
        var pending = new Stack<Term>();
        pending.Push(clause);
        while (pending.Count > 0)
        {
            if (pending.Pop() is not CompoundTerm c) continue;
            if (foreign.Contains(Fid(new PredicateRef(c.Functor, c.Args.Length)))) return true;
            foreach (Term a in c.Args) pending.Push(a);
        }
        return false;
    }

    /// <summary>The meta-argument positions of what a call in
    /// <paramref name="module"/> reaches, as <see cref="PrologEngine.MetaArgSpec"/>
    /// answers in an engine that has the program loaded.</summary>
    public Func<int, string?, int[]?> SpecOf(string module, IReadOnlyList<ShmoImportEntry> imports)
    {
        var from = new Dictionary<int, string>();
        foreach (var imp in imports) from.TryAdd(Fid(imp.Pred), imp.Source);
        return (fid, local) =>
        {
            string? owner = local ?? (from.TryGetValue(fid, out string? source) ? source : null);
            if (owner is null)
                owner = _byModule.TryGetValue(module, out var own) && own.ContainsKey(fid) ? module
                    : _publics.GetValueOrDefault(fid);
            if (owner is not null && _byModule.TryGetValue(owner, out var templates)
                && templates.TryGetValue(fid, out Term? t))
                return ModuleRewrite.MetaArgSpecOfTemplate(t,
                    system: Shumway.Builtins.BuiltinsRegistry.TryGetByFunctor(fid, out _));
            return ModuleRewrite.DefaultMetaArgSpec(fid, local);
        };
    }

    internal static int Fid(PredicateRef p)
        => Shumway.Core.FunctorTable.Intern(
            Shumway.Core.AtomTable.Intern(p.Name, permanent: true).Id, p.Arity);
}
