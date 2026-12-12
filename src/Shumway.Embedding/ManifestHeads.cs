using Shumway.Compiler.Ast;

namespace Shumway.Embedding;

/// <summary>A module's static clauses by the predicate each defines, in the
/// module's order. It follows the manifest's list as that grows, so asking
/// what a predicate had, or whether the module defines a name, costs what
/// was added since the last question and not the module's size.
///
/// <para>An append is seen here: the list is longer and the last clause
/// covered is where it was. Any other change to the list must be told
/// through <see cref="Drop"/> (PrologEngine.StaticClausesEdited): one that
/// keeps the length and the last clause looks like no change at all.</para></summary>
internal sealed class ManifestHeads
{
    private readonly List<Clause> _clauses;
    // A predicate's one clause, or the list of its clauses: most predicates
    // of a large module have one, and a list for each doubled the index.
    private readonly Dictionary<int, object> _byHead = new();
    private int _covered;
    private Clause? _last;
    private Dictionary<int, int>? _checked;

    /// <summary>Times the index was taken from every clause of the module.</summary>
    public long Builds;

    public ManifestHeads(List<Clause> clauses) => _clauses = clauses;

    /// <summary>The list changed otherwise than by an append.</summary>
    public void Drop()
    {
        _byHead.Clear();
        _covered = 0;
        _last = null;
    }

    private void Sync()
    {
        int count = _clauses.Count;
        if (count == _covered && (count == 0 || ReferenceEquals(_clauses[count - 1], _last))) return;
        if (count < _covered || (_covered > 0 && !ReferenceEquals(_clauses[_covered - 1], _last)))
            Drop();
        if (_covered == 0 && count > 0) Builds++;
        for (int i = _covered; i < count; i++)
        {
            Clause c = _clauses[i];
            if (c.Kind == ClauseKind.Directive) continue;
            int fid = ConsultPipeline.HeadFunctorIdOf(c);
            if (!_byHead.TryGetValue(fid, out object? held)) _byHead[fid] = c;
            else if (held is List<Clause> list) list.Add(c);
            else _byHead[fid] = new List<Clause>(2) { (Clause)held, c };
        }
        _covered = count;
        _last = count > 0 ? _clauses[count - 1] : null;
    }

    /// <summary>Whether a clause of the module defines <paramref name="fid"/>.</summary>
    public bool Defines(int fid)
    {
        Sync();
        return _byHead.ContainsKey(fid);
    }

    /// <summary>The predicates the module's clauses define.</summary>
    public Dictionary<int, object>.KeyCollection Heads
    {
        get
        {
            Sync();
            return _byHead.Keys;
        }
    }

    /// <summary>Whether the module has a clause of <paramref name="fid"/>
    /// that is not one of <paramref name="clauses"/>.</summary>
    public bool HasClauseOutside(int fid, HashSet<Clause> clauses)
    {
        Sync();
        if (!_byHead.TryGetValue(fid, out object? held)) return false;
        if (held is not List<Clause> list) return !clauses.Contains((Clause)held);
        foreach (Clause c in list)
            if (!clauses.Contains(c)) return true;
        return false;
    }

    /// <summary>Adds the module's clauses of <paramref name="fid"/> to
    /// <paramref name="to"/>, in the module's order.</summary>
    public void AppendClausesOf(int fid, List<Clause> to)
    {
        Sync();
        if (!_byHead.TryGetValue(fid, out object? held)) return;
        if (held is List<Clause> list) to.AddRange(list);
        else to.Add((Clause)held);
    }

    /// <summary>Whether the index holds what a pass over the module finds.
    /// For the debug check of a change that was not told.</summary>
    public bool IsCurrent()
    {
        Sync();
        var seen = _checked ??= new Dictionary<int, int>();
        seen.Clear();
        foreach (Clause c in _clauses)
        {
            if (c.Kind == ClauseKind.Directive) continue;
            int fid = ConsultPipeline.HeadFunctorIdOf(c);
            seen.TryGetValue(fid, out int n);
            if (!_byHead.TryGetValue(fid, out object? held)) return false;
            Clause? at = held is List<Clause> list ? (n < list.Count ? list[n] : null) : (n == 0 ? (Clause)held : null);
            if (!ReferenceEquals(at, c)) return false;
            seen[fid] = n + 1;
        }
        if (seen.Count != _byHead.Count) return false;
        foreach (var (fid, held) in _byHead)
            if (seen[fid] != (held is List<Clause> list ? list.Count : 1)) return false;
        return true;
    }
}
