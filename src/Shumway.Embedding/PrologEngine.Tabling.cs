using Shumway.Compiler.Ast;
using Shumway.Core;

namespace Shumway.Embedding;

// ADR-077, section 8: a table is emptied when clauses it was computed from
// change. What a tabled predicate can reach is read off the text of the
// program, when its generator first runs.
public sealed partial class PrologEngine
{
    // Every predicate of the program by the atom of its name: the static
    // ones with their clauses, the dynamic ones by key, the tabled ones.
    private sealed class NamedPredicate
    {
        public int Functor, Arity;
        public bool Dynamic;
        /// <summary>Code of a bundle that came with no clause terms.</summary>
        public bool NoText;
    }

    private Dictionary<string, List<NamedPredicate>>? _tableNameIndex;
    private int _tableNameIndexDynamics;

    private Dictionary<string, List<NamedPredicate>> TableNameIndex()
    {
        if (_tableNameIndex is { } known && _tableNameIndexDynamics == _dynStore.Functors.Count) return known;
        var index = new Dictionary<string, List<NamedPredicate>>();
        void Add(string name, NamedPredicate p)
        {
            if (!index.TryGetValue(name, out var list)) index[name] = list = new List<NamedPredicate>();
            list.Add(p);
        }
        foreach (int fid in StaticHeadFunctors())
        {
            var (atomId, arity) = FunctorTable.Lookup(fid);
            Add(AtomTable.GetById(atomId)!.Name, new NamedPredicate { Functor = fid, Arity = arity });
        }
        foreach (int key in _dynStore.Functors)
        {
            int bare = ModuleQualify.TryDemangle(key, out int moduleAtom, out int demangled)
                && _modules.ContainsKey(AtomTable.GetById(moduleAtom)?.Name ?? "") ? demangled : key;
            var (atomId, arity) = FunctorTable.Lookup(bare);
            Add(AtomTable.GetById(atomId)!.Name, new NamedPredicate { Functor = key, Arity = arity, Dynamic = true });
        }
        foreach (var (name, arity) in _codeWithoutText)
            Add(name, new NamedPredicate
            {
                Functor = FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity),
                Arity = arity,
                NoText = true,
            });
        _tableNameIndexDynamics = _dynStore.Functors.Count;
        return _tableNameIndex = index;
    }

    /// <summary>Finds what the clauses of the tabled predicate
    /// <paramref name="name"/>/<paramref name="arity"/> reach, and tells the
    /// table space. A name in a clause reaches every predicate of that name
    /// with as many arguments or more, which covers a closure and a
    /// non-terminal; a term that is data counts as a call, which only empties
    /// a table more often.</summary>
    internal void NoteTableReach(string predicate, string name, int arity)
    {
        var index = TableNameIndex();
        var dynamics = new List<int>();
        var tabled = new List<string>();
        var seen = new HashSet<int>();
        var work = new List<int>();
        bool opaque = false;
        int own = FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
        int kept = FunctorTable.Intern(
            AtomTable.Intern(GeneratedNames.TableBase + name, permanent: true).Id, arity);
        seen.Add(own);
        seen.Add(kept);
        work.Add(kept);
        // A tabled predicate that is dynamic: its own clauses, in the store.
        if (index.TryGetValue(GeneratedNames.TableBase + name, out var keptNamed))
            foreach (NamedPredicate p in keptNamed)
                if (p.Dynamic && p.Arity == arity)
                {
                    dynamics.Add(p.Functor);
                    if (seen.Add(p.Functor)) work.Add(p.Functor);
                }
        // The module of the table, for the tabled predicates it calls.
        string module = predicate.Substring(0, predicate.IndexOf(':'));
        var terms = new List<Term>(32);
        while (work.Count > 0)
        {
            int fid = work[^1];
            work.RemoveAt(work.Count - 1);
            terms.Clear();
            foreach (Clause c in StaticClausesFor(fid)) terms.Add(c.Term);
            if (_dynStore.IsDynamic(fid))
                foreach (Clause c in ClausesInStore(fid)) terms.Add(c.Term);
            while (terms.Count > 0)
            {
                Term t = terms[^1];
                terms.RemoveAt(terms.Count - 1);
                string? called = null;
                int with = 0;
                if (t is CompoundTerm compound)
                {
                    called = compound.Functor;
                    with = compound.Args.Length;
                    for (int i = 0; i < with; i++) terms.Add(compound.Args[i]);
                }
                else if (t is AtomTerm atom) called = atom.Name;
                if (called is null || !index.TryGetValue(called, out var named)) continue;
                foreach (NamedPredicate p in named)
                {
                    if (p.Arity < with || !seen.Add(p.Functor)) continue;
                    // What it calls cannot be read: any change may reach it.
                    if (p.NoText) opaque = true;
                    else if (p.Dynamic)
                    {
                        dynamics.Add(p.Functor);
                        work.Add(p.Functor);
                    }
                    else if (Tables.Declared.Contains(p.Functor))
                        tabled.Add(module + ":" + called + "/" + p.Arity);
                    else work.Add(p.Functor);
                }
            }
        }
        Tables.SetReach(predicate, dynamics, tabled, opaque, _dynStore.Functors);
    }

    // The predicates of the bundles loaded with no clause terms.
    private readonly List<(string Name, int Arity)> _codeWithoutText = new();

    /// <summary>A module of a bundle was loaded with its code and no clause
    /// terms.</summary>
    internal void CodeWithoutTextLoaded(IReadOnlyList<ShmoDefinedPredicate> defined)
    {
        foreach (var d in defined) _codeWithoutText.Add((d.Indicator.Name, d.Indicator.Arity));
        _tableNameIndex = null;
    }

    /// <summary>The functor a database builtin works on when it is given
    /// <paramref name="bareFid"/> from <paramref name="module"/>: the kept
    /// one of a predicate that is dynamic and tabled, whose clauses are
    /// there; any other functor itself.</summary>
    internal int DatabaseNameFor(string? module, int bareFid)
    {
        if (Tables.KeptDynamics.Count == 0) return bareFid;
        int kept = TableSpace.KeptFunctor(bareFid);
        int key = DatabaseKeyOf(module, kept, create: false);
        return key >= 0 && Tables.KeptDynamics.Contains(key) ? kept : bareFid;
    }

    /// <summary>ADR-077: the dynamic predicate of <paramref name="key"/> is
    /// tabled. Its clauses go under <paramref name="keptKey"/>, the key of
    /// its kept name, each with that name as its head; its own name is free
    /// for the clause that calls the evaluation.</summary>
    internal void KeepDynamicTabled(int key, int keptKey, int keptFid)
    {
        Tables.KeptDynamics.Add(keptKey);
        _dynStore.MarkDynamic(keptKey);
        if (_dynamicDeclaringModule.TryGetValue(key, out string? declarer))
        {
            _dynamicDeclaringModule[keptKey] = declarer;
            _dynamicDeclaringModule.Remove(key);
        }
        if (_dynStore.HasClauses(key))
        {
            string keptName = AtomTable.GetById(FunctorTable.Lookup(keptFid).AtomId)!.Name;
            var held = new List<Clause>(ClausesInStore(key));
            foreach (Clause c in held)
                Assertz(Clause.From(ConsultPipeline.WithHead(c.Term, keptName)), keptKey);
        }
        _dynStore.UnmarkDynamic(key);
        _dynStore.RemoveSlot(key);
        InvalidateDynamicCache(key);
    }

    /// <summary>The predicate of <paramref name="key"/>, abolished, is
    /// dynamic with no clause.</summary>
    internal void DeclareDynamicAgain(int key)
    {
        _dynStore.Abolished.Remove(key);
        _dynStore.MarkDynamic(key);
    }

    /// <summary>The dynamic predicates whose clauses are single-sided rules
    /// (<c>Head =&gt; Body</c>) of a text, by store key. Such rules are
    /// compiled as written, with the error of no matching rule after them,
    /// and are not in the store; a plain clause asserted beside them would
    /// be the only one the predicate runs. An assert to one is refused.</summary>
    internal readonly HashSet<int> SingleSidedDynamics = new();

    // The program was dropped, for one to be loaded in its place.
    private void ResetTables()
    {
        Tables.Reset();
        _tableNameIndex = null;
        _codeWithoutText.Clear();
    }

    // The static clauses of the program changed (ADR-077, section 8).
    private void TablesSeeProgramChange()
    {
        _tableNameIndex = null;
        Tables.ProgramChanged();
    }
}
