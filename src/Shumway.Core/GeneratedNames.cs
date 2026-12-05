namespace Shumway.Core;

/// <summary>The names of the predicates the engine generates for a program
/// (ADR-059, amendment 2026-12-04): each starts with <c>$shum_</c>, after its
/// module's name when it has one (<c>m$$shum_disj_12</c>). The prefix is what
/// tells them from the program's predicates, which may have a leading
/// <c>$</c> of their own (<c>$lgt_load_files</c>). One copy: what names a
/// helper and what recognises one cannot drift apart.</summary>
public static class GeneratedNames
{
    public const string Prefix = "$shum_";

    /// <summary>The prefix of a query's helpers, whose names the next query
    /// uses again.</summary>
    public const string QueryPrefix = Prefix + "q_";

    /// <summary>The prefixes of the predicates that hold the base and the
    /// recursive clauses of a tabled predicate, before its name.</summary>
    public const string TableBase = Prefix + "tbase$";
    public const string TableRec = Prefix + "trec$";

    /// <summary>The prefix of the copy of a dynamic predicate's snapshot that
    /// a module runs, before the predicate's name.</summary>
    public const string Snapshot = Prefix + "snapshot$";

    /// <summary>The name of a helper of a clause: <c>$shum_kind_id</c>, or
    /// <c>$shum_q_kind_id</c> for a query's. The kind is in lower-case
    /// letters.</summary>
    public static string Helper(string kind, int id, bool ofQuery = false)
        => (ofQuery ? QueryPrefix : Prefix) + kind + "_" + id;

    /// <summary>Whether <paramref name="name"/>, bare or with its module, is a
    /// generated one.</summary>
    public static bool Is(string? name) => name is not null && Start(name) >= 0;

    public static bool Is(int functorId)
        => Is(AtomTable.GetById(FunctorTable.Lookup(functorId).AtomId)?.Name);

    /// <summary>Whether <paramref name="name"/> is a helper of a query.</summary>
    public static bool IsOfQuery(string? name)
    {
        if (name is null) return false;
        int at = Start(name);
        return at >= 0 && string.CompareOrdinal(name, at, QueryPrefix, 0, QueryPrefix.Length) == 0;
    }

    /// <summary>The kind of a helper of a clause (<c>disj</c> of
    /// <c>$shum_disj_12</c>, of <c>m$$shum_disj_12</c> and of
    /// <c>$shum_q_disj_3</c>), or null for any other name.</summary>
    public static string? HelperKind(string? name)
    {
        if (name is null) return null;
        int at = Start(name);
        if (at < 0) return null;
        int from = at + (IsOfQuery(name) ? QueryPrefix.Length : Prefix.Length);
        int i = from;
        while (i < name.Length && name[i] >= 'a' && name[i] <= 'z') i++;
        if (i == from || i >= name.Length || name[i] != '_') return null;
        int digits = i + 1, j = digits;
        while (j < name.Length && name[j] >= '0' && name[j] <= '9') j++;
        return j > digits && j == name.Length ? name.Substring(from, i - from) : null;
    }

    /// <summary>Whether <paramref name="bareName"/>, a name without its
    /// module, is a clause's helper of <paramref name="kind"/>. Not a
    /// query's.</summary>
    public static bool IsHelperOfKind(string bareName, string kind)
        => bareName.Length > Prefix.Length + kind.Length
           && bareName.StartsWith(Prefix, StringComparison.Ordinal)
           && string.CompareOrdinal(bareName, Prefix.Length, kind, 0, kind.Length) == 0
           && bareName[Prefix.Length + kind.Length] == '_';

    // Where the generated part of a name starts: at 0, or right after the '$'
    // that ends a module's name. -1 for a name that has none.
    private static int Start(string name)
    {
        int at = name.IndexOf(Prefix, StringComparison.Ordinal);
        while (at > 0 && name[at - 1] != '$')
            at = name.IndexOf(Prefix, at + 1, StringComparison.Ordinal);
        return at;
    }
}
