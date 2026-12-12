using Shumway.Compiler.Ast;

namespace Shumway.Embedding;

/// <summary>Every module's inspectable clauses by the predicate each defines,
/// in module then clause order, a grammar rule under the head it defines and
/// translated: what clause/2 and a dynamic's snapshot read. Kept until a
/// change other than an append drops it (PrologEngine.DropStaticClauseCaches);
/// a load that only adds clauses extends it.</summary>
internal sealed class StaticClausesByHead
{
    // A predicate's clauses, and the module whose compiled clauses they all
    // are: null when another module or a bundle's shipped clauses have some
    // too, where a new clause's place among them is the module order.
    private readonly Dictionary<int, (List<Clause> Clauses, ModuleManifest? Owner)> _byHead = new();

    public StaticClausesByHead(IEnumerable<ModuleManifest> modules)
    {
        foreach (var manifest in modules)
        {
            foreach (var c in manifest.Clauses) Add(c, manifest);
            foreach (var c in manifest.ShippedClauses) Add(c, null);
        }
    }

    public IReadOnlyList<Clause> For(int fid)
        => _byHead.TryGetValue(fid, out var entry) ? entry.Clauses : Array.Empty<Clause>();

    /// <summary>Takes the clauses of <paramref name="manifest"/> from
    /// <paramref name="from"/> on. False when one defines a predicate whose
    /// clauses are not all the module's own: the index is then partly
    /// extended and must go.</summary>
    public bool Extend(ModuleManifest manifest, int from)
    {
        var clauses = manifest.Clauses;
        for (int i = from; i < clauses.Count; i++)
        {
            Clause c = clauses[i];
            if (!PrologEngine.TryDefinedHeadFid(c, out int fid)) continue;
            if (_byHead.TryGetValue(fid, out var entry) && !ReferenceEquals(entry.Owner, manifest))
                return false;
            Add(c, manifest);
        }
        return true;
    }

    private void Add(Clause c, ModuleManifest? from)
    {
        if (!PrologEngine.TryDefinedHeadFid(c, out int fid)) return;
        Clause listed = PrologEngine.TranslatedForListing(c);
        if (!_byHead.TryGetValue(fid, out var entry))
        {
            _byHead[fid] = (new List<Clause> { listed }, from);
            return;
        }
        entry.Clauses.Add(listed);
        if (!ReferenceEquals(entry.Owner, from)) _byHead[fid] = (entry.Clauses, null);
    }
}
