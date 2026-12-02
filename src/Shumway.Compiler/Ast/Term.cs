using Shumway.Compiler.Lexer;

namespace Shumway.Compiler.Ast;

/// <summary>
/// Base type for the parser's output. A <see cref="Term"/> mirrors Prolog's notion of
/// a syntactic term: atoms, variables, numbers, strings, and compound terms. List
/// syntax (<c>[a, b | T]</c>) and curly-brace syntax (<c>{X}</c>) are desugared into
/// compound terms with functors <c>"."</c> and <c>"{}"</c> respectively.
///
/// <para>Subclasses define <see cref="object.Equals(object?)"/> and
/// <see cref="object.GetHashCode"/> on their structural payload, deliberately
/// excluding <see cref="Position"/> from equality so that two terms with the same
/// shape but different source locations compare equal — vital for tests.</para>
/// </summary>
public abstract class Term
{
    /// <summary>Where in the source the term begins. Excluded from value equality.</summary>
    public SourcePosition Position { get; init; }

    /// <summary>Reads this term as text: an atom's name, or the characters of a
    /// proper list of one-character atoms or of character codes.
    ///
    /// <para>Text reaches C# as one of two things, decided by what it is in
    /// Prolog and never by how it was stored (ADR-047 decision 6): text as a
    /// value is an atom, text as a sequence is a list. This is the one call
    /// that reads both, for the caller who wants the characters and does not
    /// care which shape they arrived in. A list mixing chars and codes is not
    /// text; the empty list is the atom <c>[]</c> and reads as <c>""</c>.</para></summary>
    public bool TryAsText(out string text)
    {
        switch (this)
        {
            case AtomTerm a when a.Name == "[]":
                text = "";
                return true;
            case AtomTerm a:
                text = a.Name;
                return true;
            case StringTerm s:
                text = s.Content;
                return true;
        }

        var sb = new System.Text.StringBuilder();
        Term cursor = this;
        bool? chars = null;
        while (cursor is CompoundTerm { Functor: ".", Args.Length: 2 } cons)
        {
            switch (cons.Args[0])
            {
                case AtomTerm c when chars != false && Shumway.Core.Utf16Text.IsOneCodePoint(c.Name):
                    chars = true;
                    sb.Append(c.Name);
                    break;
                case IntTerm n when chars != true && Shumway.Core.Utf16Text.IsScalarValue((long)n.Value):
                    chars = false;
                    Shumway.Core.Utf16Text.AppendCodePoint(sb, (int)n.Value);
                    break;
                default:
                    text = "";
                    return false;
            }
            cursor = cons.Args[1];
        }
        if (cursor is not AtomTerm { Name: "[]" })
        {
            text = "";
            return false;
        }
        text = sb.ToString();
        return true;
    }
}

public sealed class AtomTerm : Term
{
    public string Name { get; }

    // The atom last resolved, taken again on each use: a transient atom dies
    // once nothing claims it and its id goes to another name (ADR-003), so a
    // cached id alone goes stale. Not part of Equals/GetHashCode.
    private Shumway.Core.Atom? _atom;

    public AtomTerm(string name) => Name = name;

    /// <summary>Constructor for builders that already hold the
    /// atom's interned id (e.g. <c>TermReader.Materialize</c> reading a heap
    /// cell), seeding the cache so later consumers skip the by-name intern.</summary>
    public AtomTerm(string name, int atomId)
    {
        Name = name;
        _atom = Shumway.Core.AtomTable.GetById(atomId);
    }

    /// <summary>The atom's global <c>AtomTable</c> id, interned
    /// (transient tier) on first use and cached on the node, and interned
    /// again once the cached atom died. Callers that require the atom pinned
    /// permanent must still promote it themselves via
    /// <c>AtomTable.Intern(name, permanent: true)</c>; promotion keeps the
    /// atom, so the cache stays valid across tier changes.</summary>
    public int ResolveAtomId()
    {
        var atom = Volatile.Read(ref _atom);
        if (atom is null || !Shumway.Core.AtomTable.Retake(atom))
            Volatile.Write(ref _atom, atom = Shumway.Core.AtomTable.Intern(Name));
        return atom.Id;
    }

    public override bool Equals(object? obj) => obj is AtomTerm o && Name == o.Name;
    public override int GetHashCode() => HashCode.Combine(typeof(AtomTerm), Name);
    public override string ToString() => Name;
}

public sealed class VarTerm : Term
{
    public string Name { get; }

    /// <summary>True for a cycle back-edge produced by <c>TermReader</c>: the
    /// variable stands for an enclosing compound (the one whose
    /// <see cref="CompoundTerm.CycleId"/> equals <see cref="Name"/>), keeping
    /// the AST a tree. Only <c>Materializer</c> consults it, to re-tie the
    /// knot on the heap; a parser variable never has it, so a source variable
    /// named <c>_C42</c> cannot be mistaken for a back-edge.</summary>
    public bool IsCycleBack { get; }

    public VarTerm(string name) => Name = name;

    public VarTerm(string name, bool isCycleBack)
    {
        Name = name;
        IsCycleBack = isCycleBack;
    }

    public override bool Equals(object? obj) => obj is VarTerm o && Name == o.Name;
    public override int GetHashCode() => HashCode.Combine(typeof(VarTerm), Name);
    public override string ToString() => Name;
}

public sealed class IntTerm : Term
{
    public long Value { get; }
    public IntTerm(long value) => Value = value;

    public override bool Equals(object? obj) => obj is IntTerm o && Value == o.Value;
    public override int GetHashCode() => HashCode.Combine(typeof(IntTerm), Value);
    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>An integer too large for the 60-bit inline cell range. Materialised
/// onto the heap via the engine's BigInteger side-table (<c>Tag.BigInt</c>).
/// Surfaces at the AST layer whenever an arithmetic operation overflows
/// <see cref="IntTerm.Value"/>'s long range or whenever the heap is read back
/// and finds a bigint cell.</summary>
public sealed class BigIntTerm : Term
{
    public System.Numerics.BigInteger Value { get; }
    public BigIntTerm(System.Numerics.BigInteger value) => Value = value;

    public override bool Equals(object? obj) => obj is BigIntTerm o && Value == o.Value;
    public override int GetHashCode() => HashCode.Combine(typeof(BigIntTerm), Value);
    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class FloatTerm : Term
{
    public double Value { get; }
    // Negative zero folds to 0.0 at the node, mirroring Cell.MakeFloat: the
    // ISO float value set has one zero, and AST-side renderers (listing,
    // folding) must agree with the heap.
    public FloatTerm(double value) => Value = value == 0.0 ? 0.0 : value;

    public override bool Equals(object? obj) => obj is FloatTerm o && Value == o.Value;
    public override int GetHashCode() => HashCode.Combine(typeof(FloatTerm), Value);
    public override string ToString() => Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>An exact rational <c>Num/Den</c> (ADR-039), always in canonical
/// form (<c>Den &gt; 1</c>, reduced) — an integral value is an
/// <see cref="IntTerm"/> / <see cref="BigIntTerm"/>, never this. Materialises
/// to a <c>Tag.Rational</c> cell; surfaces here when the heap is read back and
/// finds one.</summary>
public sealed class RationalTerm : Term
{
    public System.Numerics.BigInteger Num { get; }
    public System.Numerics.BigInteger Den { get; }
    public RationalTerm(System.Numerics.BigInteger num, System.Numerics.BigInteger den)
    {
        Num = num;
        Den = den;
    }

    public override bool Equals(object? obj) => obj is RationalTerm o && Num == o.Num && Den == o.Den;
    public override int GetHashCode() => HashCode.Combine(typeof(RationalTerm), Num, Den);
    public override string ToString() => $"{Num} rdiv {Den}";
}

/// <summary>A text literal the compiler will pack (ADR-047). It is not a string
/// type: it denotes the list of characters or of codes named by
/// <see cref="Kind"/>, and that is what it materialises into. The node exists so
/// the compiler can carry a whole literal to the packer without building the
/// cons list first.</summary>
public sealed class StringTerm : Term
{
    public string Content { get; }
    public Shumway.Core.TextKind Kind { get; }

    public StringTerm(string content, Shumway.Core.TextKind kind)
    {
        Content = content;
        Kind = kind;
    }

    public override bool Equals(object? obj) =>
        obj is StringTerm o && Content == o.Content && Kind == o.Kind;
    public override int GetHashCode() => HashCode.Combine(typeof(StringTerm), Content, Kind);
    public override string ToString() => $"\"{Content}\"";
}

public sealed class CompoundTerm : Term
{
    public string Functor { get; }
    public Term[] Args { get; }

    // The name atom last resolved and its functor id, taken again on each use
    // like AtomTerm's atom. The id is written before the atom: a reader that
    // sees an atom sees its functor, or one resolved later for the same name
    // and arity. Excluded from value equality.
    private Shumway.Core.Atom? _name;
    private int _functorId;

    public CompoundTerm(string functor, Term[] args)
    {
        Functor = functor;
        Args = args;
    }

    /// <summary>Constructor for builders that already hold the
    /// compound's interned functor id (e.g. <c>TermReader</c> reading a
    /// functor heap cell), seeding the cache.</summary>
    public CompoundTerm(string functor, Term[] args, int functorId)
    {
        Functor = functor;
        Args = args;
        Seed(functorId);
    }

    private void Seed(int functorId)
    {
        if (!Shumway.Core.FunctorTable.TryLookup(functorId, out var entry)) return;
        _functorId = functorId;
        _name = Shumway.Core.AtomTable.GetById(entry.AtomId);
    }

    /// <summary>Set by <c>TermReader</c> on a compound that is the target of
    /// one or more cycle back-edges: every descendant
    /// <see cref="VarTerm"/> whose <c>IsCycleBack</c> name equals this id
    /// stands for this node. The tree stays acyclic (value equality and
    /// every walker are unaffected); <c>Materializer</c> uses the pair to
    /// rebuild the rational tree on the heap. Excluded from value
    /// equality, like the cached functor id.</summary>
    public string? CycleId { get; }

    public CompoundTerm(string functor, Term[] args, int functorId, string? cycleId)
    {
        Functor = functor;
        Args = args;
        Seed(functorId);
        CycleId = cycleId;
    }

    /// <summary>The compound's global <c>FunctorTable</c> id,
    /// interned on first use (atom transient-tier) and cached on the node,
    /// and interned again once the cached name atom died. Functor ids are
    /// canonical — one id per (atom, arity) pair — so a direct id comparison
    /// is equivalent to comparing name and arity.</summary>
    public int ResolveFunctorId()
    {
        var name = Volatile.Read(ref _name);
        if (name is not null && Shumway.Core.AtomTable.Retake(name)) return _functorId;
        name = Shumway.Core.AtomTable.Intern(Functor);
        int id = Shumway.Core.FunctorTable.Intern(name.Id, Args.Length);
        _functorId = id;
        Volatile.Write(ref _name, name);
        return id;
    }

    // Not recursive: a list is as deep as it is long. The walk goes on with the
    // last compound argument (a list's tail) and stacks the others, so a list
    // needs no stack at all.
    public override bool Equals(object? obj)
    {
        if (obj is not CompoundTerm o) return false;
        CompoundTerm a = this, b = o;
        Stack<(CompoundTerm, CompoundTerm)>? pending = null;
        while (true)
        {
            if (a.Functor != b.Functor || a.Args.Length != b.Args.Length) return false;
            CompoundTerm? nextA = null, nextB = null;
            for (int i = 0; i < a.Args.Length; i++)
            {
                Term x = a.Args[i], y = b.Args[i];
                if (x is CompoundTerm cx)
                {
                    if (y is not CompoundTerm cy) return false;
                    if (nextA is not null) (pending ??= new()).Push((nextA, nextB!));
                    nextA = cx;
                    nextB = cy;
                }
                else if (!x.Equals(y)) return false;
            }
            if (nextA is null)
            {
                if (pending is not { Count: > 0 }) return true;
                (nextA, nextB) = pending.Pop();
            }
            a = nextA;
            b = nextB!;
        }
    }

    public override int GetHashCode() => HashCode.Combine(typeof(CompoundTerm), Functor, Args.Length);

    // Not recursive, for the same reason: what is left to write is on a stack,
    // a term or the text that follows it.
    public override string ToString()
    {
        if (Args.Length == 0) return Functor;
        var sb = new System.Text.StringBuilder();
        var work = new Stack<object>();
        work.Push(this);
        while (work.Count > 0)
        {
            object item = work.Pop();
            if (item is CompoundTerm { Args.Length: > 0 } c)
            {
                sb.Append(c.Functor).Append('(');
                work.Push(")");
                for (int i = c.Args.Length - 1; i >= 0; i--)
                {
                    work.Push(c.Args[i]);
                    if (i > 0) work.Push(", ");
                }
            }
            else
            {
                sb.Append(item is string text ? text : item.ToString());
            }
        }
        return sb.ToString();
    }
}
