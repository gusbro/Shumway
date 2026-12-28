using Shumway.Compiler.Ast;

namespace Shumway.Embedding;

/// <summary>ADR-056, in a link: the <c>meta_predicate</c> declarations of
/// every module the link sees. A file compiled apart knows its own and the
/// prelude's, so what it hands to another module's meta-predicate went without
/// its module; the link compiles it again with the declarations it calls
/// into.</summary>
internal sealed class LinkMetaTemplates
{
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

    private static int Fid(PredicateRef p)
        => Shumway.Core.FunctorTable.Intern(
            Shumway.Core.AtomTable.Intern(p.Name, permanent: true).Id, p.Arity);
}
