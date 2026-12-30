namespace Shumway.Compiler.Parsing;

/// <summary>
/// Mutable registry of Prolog operators. Each operator is keyed by name and kind
/// (prefix, infix, postfix); the same atom can have multiple definitions across
/// different kinds — <c>-</c> is both a unary prefix and a binary infix, for
/// example. <see cref="Default"/> returns a freshly-built table seeded with the
/// the ISO operators grammar-processing code most commonly uses.
///
/// <para>The parser consults the table at every potential operator position to
/// decide whether the current atom is acting as a prefix, infix or postfix
/// operator (or just as a plain atom). The <c>:- op(P, T, N)</c> directive will
/// later mutate the table at parse time.</para>
/// </summary>
public sealed class OperatorTable
{
    private readonly Dictionary<string, OperatorInfo> _byName = new();

    /// <summary>ADR-046 — the table this layer inherits from (a module's
    /// layer sits over the <c>user</c> table), or null for a root table.
    /// Lookups fall through to the parent when this layer has no opinion
    /// for the (name, fixity) pair; a local <c>op(0, T, N)</c> records a
    /// tombstone that hides the parent's definition for this layer only.</summary>
    public OperatorTable? Parent { get; }

    public OperatorTable() { }
    public OperatorTable(OperatorTable? parent) => Parent = parent;

    /// <summary>Registers an operator in this layer. Replaces any prior
    /// definition of the same (name, fixity) pair. Precedence <c>0</c>
    /// removes: in a root table the entry disappears; in a layered table it
    /// becomes a tombstone shadowing the parent (ADR-046).</summary>
    public void Define(string name, int precedence, OperatorType type)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (precedence < 0 || precedence > 1200)
            throw new ArgumentOutOfRangeException(nameof(precedence),
                $"Operator precedence must be in [0, 1200]; was {precedence}.");

        if (!_byName.TryGetValue(name, out var info))
        {
            if (precedence == 0 && Parent is null) return;
            info = new OperatorInfo();
            _byName[name] = info;
        }

        if (type.IsPrefix())
        {
            info.PrefixPrecedence = precedence == 0 ? null : precedence;
            info.PrefixType = type;
            info.PrefixSet = true;
        }
        else if (type.IsInfix())
        {
            info.InfixPrecedence = precedence == 0 ? null : precedence;
            info.InfixType = type;
            info.InfixSet = true;
        }
        else // postfix
        {
            info.PostfixPrecedence = precedence == 0 ? null : precedence;
            info.PostfixType = type;
            info.PostfixSet = true;
        }

        if (Parent is null && info.IsEmpty) _byName.Remove(name);
        OnDefine?.Invoke(name, precedence, type);
    }

    // The operators of Arity/Prolog32 that the standard table has otherwise,
    // or not at all, as its current_op/3 lists them. The bit operators and
    // the comparisons bind looser than + and -, `->` tighter than a comma,
    // and a prefix minus looser than `*`: the same text is another term.
    private static readonly (string Name, int Precedence, OperatorType Type)[] ArityOperators =
    {
        ("..", 200, OperatorType.Yfx),
        ("&", 300, OperatorType.Fy), ("*", 300, OperatorType.Fy), ("\\", 300, OperatorType.Fy),
        ("^", 300, OperatorType.Xfy),
        ("+", 500, OperatorType.Fx), ("-", 500, OperatorType.Fx), (":", 500, OperatorType.Xfy),
        ("<<", 550, OperatorType.Yfx), (">>", 550, OperatorType.Yfx),
        ("<", 600, OperatorType.Xfx), ("=<", 600, OperatorType.Xfx),
        (">", 600, OperatorType.Xfx), (">=", 600, OperatorType.Xfx),
        ("=:=", 650, OperatorType.Xfx), ("=\\=", 650, OperatorType.Xfx),
        ("/\\", 655, OperatorType.Yfx), ("\\+/", 660, OperatorType.Yfx), ("\\/", 665, OperatorType.Yfx),
        ("and", 670, OperatorType.Yfx), ("or", 675, OperatorType.Yfx),
        ("=", 700, OperatorType.Xfy), ("->", 800, OperatorType.Xfy),
        ("case", 900, OperatorType.Fx), ("\\+", 900, OperatorType.Fy), ("not", 900, OperatorType.Fy),
        ("spy", 900, OperatorType.Fy), ("nospy", 900, OperatorType.Fy),
        ("define", 1150, OperatorType.Fy), ("extrn", 1150, OperatorType.Fy), ("mode", 1150, OperatorType.Fy),
        ("module", 1150, OperatorType.Fy), ("public", 1150, OperatorType.Fy), ("visible", 1150, OperatorType.Fy),
    };

    /// <summary>Sets the operators of Arity/Prolog32 over this table
    /// (arity_compat), or puts back what <see cref="Default"/> has for each of
    /// them. The operators the standard has and that dialect has not stay.</summary>
    public void UseArityOperators(bool on)
    {
        OperatorTable? standard = on ? null : Default();
        foreach (var (name, precedence, type) in ArityOperators)
        {
            if (on)
            {
                Define(name, precedence, type);
                continue;
            }
            int was = 0;
            OperatorType wasType = type;
            if (type.IsPrefix())
            {
                if (standard!.TryGetPrefix(name, out int p, out var t)) (was, wasType) = (p, t);
            }
            else if (standard!.TryGetInfix(name, out int p, out var t)) (was, wasType) = (p, t);
            Define(name, was, wasType);
        }
    }

    /// <summary>Back to the operators of <see cref="Default"/>.</summary>
    public void Reset()
    {
        _byName.Clear();
        foreach (var (name, info) in Default()._byName) _byName[name] = info;
    }

    /// <summary>Fired after every successful <see cref="Define"/>. The embedding
    /// layer uses it to attribute each operator to the module whose consult
    /// defined it (a <c>:- op</c> is applied here, at parse time), so
    /// separate-compilation emits each module's own operators into its object.</summary>
    public Action<string, int, OperatorType>? OnDefine;

    public bool TryGetPrefix(string name, out int precedence, out OperatorType type)
    {
        for (OperatorTable? t = this; t is not null; t = t.Parent)
        {
            if (t._byName.TryGetValue(name, out var info) && info.PrefixSet)
            {
                if (info.PrefixPrecedence is int p)
                {
                    precedence = p;
                    type = info.PrefixType;
                    return true;
                }
                break;   // tombstone — the parent's definition stays hidden
            }
        }
        precedence = 0;
        type = default;
        return false;
    }

    public bool TryGetInfix(string name, out int precedence, out OperatorType type)
    {
        for (OperatorTable? t = this; t is not null; t = t.Parent)
        {
            if (t._byName.TryGetValue(name, out var info) && info.InfixSet)
            {
                if (info.InfixPrecedence is int p)
                {
                    precedence = p;
                    type = info.InfixType;
                    return true;
                }
                break;
            }
        }
        precedence = 0;
        type = default;
        return false;
    }

    public bool TryGetPostfix(string name, out int precedence, out OperatorType type)
    {
        for (OperatorTable? t = this; t is not null; t = t.Parent)
        {
            if (t._byName.TryGetValue(name, out var info) && info.PostfixSet)
            {
                if (info.PostfixPrecedence is int p)
                {
                    precedence = p;
                    type = info.PostfixType;
                    return true;
                }
                break;
            }
        }
        precedence = 0;
        type = default;
        return false;
    }

    /// <summary>Enumerates every (priority, type, name) currently
    /// registered. Each (name, fixity) pair produces one entry, so an
    /// atom that's both prefix and infix (e.g. <c>-</c>) appears
    /// twice. Used by <c>current_op/3</c> (ISO §8.14.4) to drive its
    /// backtracking enumeration.</summary>
    public IEnumerable<(int Precedence, OperatorType Type, string Name)> Enumerate()
    {
        // The effective view: this layer's entries shadow the parent's per
        // (name, fixity); tombstones claim the slot and yield nothing, so
        // a locally-removed inherited operator does not reappear.
        var seenPrefix = new HashSet<string>();
        var seenInfix = new HashSet<string>();
        var seenPostfix = new HashSet<string>();
        for (OperatorTable? t = this; t is not null; t = t.Parent)
        {
            foreach (var (name, info) in t._byName)
            {
                if (info.PrefixSet && seenPrefix.Add(name)
                    && info.PrefixPrecedence is int pp)
                    yield return (pp, info.PrefixType, name);
                if (info.InfixSet && seenInfix.Add(name)
                    && info.InfixPrecedence is int ip)
                    yield return (ip, info.InfixType, name);
                if (info.PostfixSet && seenPostfix.Add(name)
                    && info.PostfixPrecedence is int ppx)
                    yield return (ppx, info.PostfixType, name);
            }
        }
    }

    /// <summary>The entries of this layer only (no parent) — what a module
    /// itself declared. Separate compilation persists exactly this set.</summary>
    public IEnumerable<(int Precedence, OperatorType Type, string Name)> EnumerateLocal()
    {
        foreach (var (name, info) in _byName)
        {
            if (info.PrefixSet && info.PrefixPrecedence is int pp)
                yield return (pp, info.PrefixType, name);
            if (info.InfixSet && info.InfixPrecedence is int ip)
                yield return (ip, info.InfixType, name);
            if (info.PostfixSet && info.PostfixPrecedence is int ppx)
                yield return (ppx, info.PostfixType, name);
        }
    }

    /// <summary>Returns a fresh table seeded with the operators common to ISO and
    /// SWI-style Prolog. Edits to the returned table do not affect future
    /// invocations.</summary>
    public static OperatorTable Default()
    {
        var t = new OperatorTable();

        // Clause / directive
        t.Define(":-", 1200, OperatorType.Xfx);
        t.Define("-->", 1200, OperatorType.Xfx);
        t.Define(":-", 1200, OperatorType.Fx);
        t.Define("?-", 1200, OperatorType.Fx);

        // Module-level directive heads (common public/dynamic-style declarations)
        t.Define("public", 1150, OperatorType.Fx);
        t.Define("dynamic", 1150, OperatorType.Fx);
        // Arity-Prolog alias for `dynamic`. Accepted at the
        // same precedence so `:- visible foo/N.` parses identically to
        // `:- dynamic foo/N.`; the directive handler treats them as
        // synonyms.
        t.Define("visible", 1150, OperatorType.Fx);
        t.Define("discontiguous", 1150, OperatorType.Fx);
        t.Define("multifile", 1150, OperatorType.Fx);
        t.Define("module_transparent", 1150, OperatorType.Fx);
        t.Define("volatile", 1150, OperatorType.Fx);
        // SWI/SICStus `:- meta_predicate foo(0,?), bar(:,+).` — the prefix
        // operator so it parses (the directive is no-op'd at consult time).
        // Without it, a library declaring meta_predicate before any op-defining
        // load (SWI's library(assoc), …) fails to parse. ADR-040.
        t.Define("meta_predicate", 1150, OperatorType.Fx);
        // Note: SWI's `as` (xfx 700) and `thread_local` (fx 1150) are not in the
        // default table — `as` in particular breaks programs using `as` as a
        // predicate/nonterminal head. The swi dialect load scope defines them
        // for the duration of an SWI library consult (PrologEngine.WithDialect).
        // Single-sided-unification (SSU) rule `Head => Body` — a clause form of
        // the engine, like DCG `-->`. The operator lets it parse; SsuTransform
        // rewrites the clause.
        t.Define("=>", 1200, OperatorType.Xfx);
        t.Define("table", 1150, OperatorType.Fx);
        t.Define("mode", 1150, OperatorType.Fx);
        t.Define("ensure_linked", 1150, OperatorType.Fx);
        t.Define("native", 1150, OperatorType.Fx);   // ADR-024 — `:- native fn/N`
        // SWI/ISO-style load-time goal directive: `:- initialization main.`
        // parses without parens (SWI declares the same fx 1150 operator).
        t.Define("initialization", 1150, OperatorType.Fx);

        // Control. `|` is the DCG operator of TS 13211-3, at the priority the
        // TS gives it, above `;`. The Part 1 table alone has no bar, and the
        // Neumerkel Part 1 suite's row #285 (`X=[(a|b)]` a syntax error by
        // default) is knowingly lost to it, as GNU and SWI lose it. op/3
        // may remove it (then `(a|b)` is a syntax error, DCG bodies too) or
        // re-declare it infix above 1000 (Cor.2).
        t.Define("|", 1105, OperatorType.Xfy);
        t.Define(";", 1100, OperatorType.Xfy);
        t.Define("->", 1050, OperatorType.Xfy);
        t.Define("*->", 1050, OperatorType.Xfy);
        t.Define(",", 1000, OperatorType.Xfy);

        // Negation. `not` is deliberately not an operator here — ISO, GNU
        // and SWI all leave it a plain atom (`X == not` must parse); the
        // arity_compat scope defines it (Arity writes `not Goal`).
        t.Define("\\+", 900, OperatorType.Fy);

        // Comparison and unification
        t.Define("=", 700, OperatorType.Xfx);
        t.Define("\\=", 700, OperatorType.Xfx);
        t.Define("==", 700, OperatorType.Xfx);
        t.Define("\\==", 700, OperatorType.Xfx);
        t.Define("@<", 700, OperatorType.Xfx);
        t.Define("@>", 700, OperatorType.Xfx);
        t.Define("@=<", 700, OperatorType.Xfx);
        t.Define("@>=", 700, OperatorType.Xfx);
        // Variant (structural) equivalence — X and Y equal up to a consistent
        // variable renaming. A first-class comparison operator/predicate.
        t.Define("=@=", 700, OperatorType.Xfx);
        t.Define("\\=@=", 700, OperatorType.Xfx);
        t.Define("=..", 700, OperatorType.Xfx);
        t.Define("is", 700, OperatorType.Xfx);
        t.Define("=:=", 700, OperatorType.Xfx);
        t.Define("=\\=", 700, OperatorType.Xfx);
        t.Define("<", 700, OperatorType.Xfx);
        t.Define(">", 700, OperatorType.Xfx);
        t.Define("=<", 700, OperatorType.Xfx);
        t.Define(">=", 700, OperatorType.Xfx);
        t.Define("?=", 700, OperatorType.Xfx);

        // Arithmetic
        t.Define("+", 500, OperatorType.Yfx);
        t.Define("-", 500, OperatorType.Yfx);
        t.Define("/\\", 500, OperatorType.Yfx);
        t.Define("\\/", 500, OperatorType.Yfx);
        // Not an ISO operator (GNU and Scryer do not declare it); SWI is the
        // only system that does, at 400 yfx.
        t.Define("xor", 400, OperatorType.Yfx);

        t.Define("*", 400, OperatorType.Yfx);
        t.Define("/", 400, OperatorType.Yfx);
        t.Define("//", 400, OperatorType.Yfx);
        t.Define("rdiv", 400, OperatorType.Yfx);   // exact rational division (ADR-039)
        t.Define("mod", 400, OperatorType.Yfx);
        t.Define("rem", 400, OperatorType.Yfx);
        t.Define("div", 400, OperatorType.Yfx);
        t.Define("<<", 400, OperatorType.Yfx);
        t.Define(">>", 400, OperatorType.Yfx);

        t.Define("**", 200, OperatorType.Xfx);
        t.Define("^", 200, OperatorType.Xfy);

        // Unary
        t.Define("-", 200, OperatorType.Fy);
        t.Define("+", 200, OperatorType.Fy);
        t.Define("\\", 200, OperatorType.Fy);

        // Module qualification. 600 xfy is what GNU, SWI and Scryer all use
        // (measured, not assumed) — ISO 13211-1 does not define `:` at all, so
        // the de-facto table is the whole authority. It puts `:` looser than
        // `/`, so `m:f/0` reads as `m:(f/0)`: the qualifier is outside the
        // predicate indicator, as in every one of those systems.
        t.Define(":", 600, OperatorType.Xfy);

        return t;
    }

    private sealed class OperatorInfo
    {
        public int? PrefixPrecedence;
        public OperatorType PrefixType;
        public bool PrefixSet;      // this layer has an opinion (def or tombstone)
        public int? InfixPrecedence;
        public OperatorType InfixType;
        public bool InfixSet;
        public int? PostfixPrecedence;
        public OperatorType PostfixType;
        public bool PostfixSet;

        public bool IsEmpty =>
            PrefixPrecedence is null && InfixPrecedence is null && PostfixPrecedence is null;
    }
}
