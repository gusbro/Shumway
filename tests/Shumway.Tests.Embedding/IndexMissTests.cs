using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-007, amendment: a call whose key the predicate has no clause
/// for goes to a <c>fail</c> when no clause has a variable at that argument.
/// The index decides it from the argument's tag and value alone, so what it
/// takes for a miss has to be what no clause can unify with: these are the
/// answers, in the three tiers. Where the miss goes is pinned on the bytecode
/// (<c>Shumway.Tests.Compiler.Wam.IndexMissTests</c>).</summary>
public class IndexMissTests
{
    private const string Program = """
        :- public t/1, n/1, s/1, l/1, k/1, w/2, m/2, v/1.
        :- public g/2, ga/3, gi/2, gw/2, tk/2, nd/2, nl/2.
        t(a). t(b). t(c).
        n(1). n(2). n(3).
        s(f(1)). s(g(2)). s(h(3)).
        l([a]). l([b]). l([c]).
        k(a). k(1). k(b). k(2).
        w(a, 1). w(b, 2). w(c, 3).
        m(a, 1). m(_, 2). m(b, 3).
        v(a). v(b). v(_).
        g(a, f(1)). g(a, g(2)). g(a, h(3)). g(b, f(1)).
        ga(a, x, 1). ga(a, y, 2). ga(a, z, 3). ga(b, w, 9).
        gi(a, 1). gi(a, 2). gi(a, 3). gi(b, 9).
        gw(a, f(1)). gw(a, _). gw(a, g(2)). gw(a, _). gw(b, k).
        tk([a|T], T). tk([b|T], T). tk([c|T], T).
        nd([p(X)|T], X-T). nd([q(X)|T], X-T). nd([r(X)|T], X-T).
        nl([p(X)|T], X-T). nl([[H|R]|T], H-R-T). nl([q(X)|T], X-T).
        """;

    private static readonly (string Name, int Arity)[] Predicates =
    {
        ("t", 1), ("n", 1), ("s", 1), ("l", 1), ("k", 1), ("w", 2), ("m", 2), ("v", 1),
        ("g", 2), ("ga", 3), ("gi", 2), ("gw", 2), ("tk", 2), ("nd", 2), ("nl", 2),
    };

    /// <summary>Tier0Bundle: the bytecode and the switch tables as a bundle
    /// stores them and the loader links them, run by the interpreter.</summary>
    public enum Mode { Tier0, Tier0Bundle, Tier1Wam, Tier1StripWam }

    public static TheoryData<Mode> Modes => new() { Mode.Tier0, Mode.Tier0Bundle, Mode.Tier1Wam, Mode.Tier1StripWam };

    private static PrologEngine Engine(Mode mode)
    {
        if (mode == Mode.Tier0)
        {
            var e0 = new PrologEngine();
            e0.IlPromotion.Threshold = 0;
            e0.ConsultString(Program);
            return e0;
        }
        var bundle = new Bundle(new[] { new BundleEntry("indexmiss", Program) });
        if (mode == Mode.Tier0Bundle)
        {
            var eb = new PrologEngine();
            eb.IlPromotion.Threshold = 0;
            eb.LoadBundle(BundleReader.FromBytes(BundleWriter.ToBytes(bundle,
                includeCompiledBytecode: true, includeCompiledIl: false)));
            return eb;
        }
        byte[] bytes = BundleWriter.ToBytes(bundle,
            includeCompiledBytecode: mode == Mode.Tier1Wam,
            includeCompiledIl: true,
            stripWam: mode == Mode.Tier1StripWam);
        var e = new PrologEngine();
        e.LoadBundle(BundleReader.FromBytes(bytes));
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        // Anti-vacuity: the answers below are the compiled code's.
        foreach (var (name, arity) in Predicates)
            Assert.True(
                e.IlPromotion.IsPromoted(FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity)),
                $"{name}/{arity} must be Tier-1 IL");
        return e;
    }

    private static int Count(PrologEngine e, string goal) => e.QueryAll(goal).Count();

    [Theory]
    [MemberData(nameof(Modes))]
    public void AKeyNoClauseHasFails(Mode mode)
    {
        var e = Engine(mode);
        foreach (string goal in new[]
                 {
                     "t(z).", "n(9).", "n(-1).", "s(z(1)).", "s(f(1, 2)).", "l([z]).",
                     "k(z).", "k(9).", "w(z, _).", "w(_, 9).", "w(a, 9).", "w(z, 9).",
                 })
            Assert.False(e.Query(goal).Success, goal);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AnArgumentOfAKindNoClauseHasFails(Mode mode)
    {
        var e = Engine(mode);
        foreach (string goal in new[]
                 {
                     // Atoms only.
                     "t(1).", "t(1.5).", "t(f(x)).", "t([x]).", "t(\"abc\").", "t([]).",
                     // Integers only: a float of the same value is another term.
                     "n(a).", "n(1.0).", "n(f(1)).", "n([1]).", "n(100000000000000000000000000).",
                     // Compounds only.
                     "s(f).", "s(1).", "s([f(1)]).", "s(\"f\").",
                     // Lists only: the empty list is an atom.
                     "l(a).", "l(f(a)).", "l(1).", "l([]).", "l(\"\").",
                     // The second argument, with the first unbound.
                     "w(_, a).", "w(_, f(1)).", "w(_, [1]).", "w(_, 1.0).",
                 })
            Assert.False(e.Query(goal).Success, goal);
    }

    /// <summary>Anti-vacuity: the index still finds what is there.</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public void TheClausesThatMatchStillAnswer(Mode mode)
    {
        var e = Engine(mode);
        foreach (string goal in new[]
                 {
                     "t(b).", "n(2).", "s(g(X)), X == 2.", "l([b]).", "l(\"c\").",
                     "k(1).", "k(b).", "w(b, X), X == 2.", "w(X, 3), X == c.",
                 })
            Assert.True(e.Query(goal).Success, goal);
        Assert.Equal(3, Count(e, "t(X)."));
        Assert.Equal(3, Count(e, "n(X)."));
        Assert.Equal(3, Count(e, "s(X)."));
        Assert.Equal(3, Count(e, "l(X)."));
        Assert.Equal(4, Count(e, "k(X)."));
        Assert.Equal(3, Count(e, "w(X, Y)."));
        Assert.Equal(1, Count(e, "s(f(X))."));
        Assert.Equal(3, Count(e, "l([X])."));
    }

    /// <summary>An argument that is not bound yet can become any key: a
    /// variable with a goal frozen on it runs every clause, as a plain one
    /// does.</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public void AnAttributedVariableRunsEveryClause(Mode mode)
    {
        var e = Engine(mode);
        Assert.True(e.Query("use_module(library(coroutining)).").Success);
        Assert.True(e.Query("freeze(X, true), t(X), X == a.").Success);
        Assert.True(e.Query("findall(x, (freeze(X, true), t(X)), L), length(L, 3).").Success);
        Assert.True(e.Query("findall(x, (freeze(X, X \\== b), t(X)), L), length(L, 2).").Success);
        Assert.True(e.Query("findall(x, (freeze(Y, true), w(a, Y)), L), length(L, 1).").Success);
    }

    /// <summary>Inside a bucket: the first argument picks it, and a second
    /// one, or a term inside the first, picks within it. A bound one the
    /// bucket has no clause for fails.</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public void InsideABucket_AKeyNoClauseHasFails(Mode mode)
    {
        var e = Engine(mode);
        foreach (string goal in new[]
                 {
                     // a key of the right kind that is not there
                     "g(a, z(1)).", "g(a, f(1, 2)).", "g(a, f(9)).", "ga(a, q, _).", "gi(a, 7).",
                     "tk([z], _).", "nd([z(1)], _).", "nd([p(1, 2)], _).",
                     // a term of another kind
                     "g(a, x).", "g(a, 1).", "g(a, 1.5).", "g(a, [1]).", "g(a, \"s\").",
                     "ga(a, 1, _).", "ga(a, f(x), _).", "ga(a, [x], _).", "ga(a, 1.5, _).",
                     "gi(a, x).", "gi(a, 1.0).", "gi(a, f(1)).", "gi(a, 100000000000000000000000000).",
                     "tk([1], _).", "tk([f(x)], _).", "tk([[a]], _).", "tk([1.5], _).",
                     "nd([p], _).", "nd([1], _).", "nd([[p(1)]], _).",
                 })
            Assert.False(e.Query(goal).Success, goal);
    }

    /// <summary>A list where the bucket is keyed by functors. It is a key of
    /// its own when a clause has a list there, and a miss when none has. A
    /// string is a list of characters, and is told the same way.</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public void InsideABucket_AListIsAKeyOrAMiss(Mode mode)
    {
        var e = Engine(mode);
        // nl/2 has a clause for a list.
        Assert.True(e.Query("nl([[1, 2], z], R), R == 1-[2]-[z].").Success);
        Assert.True(e.Query("nl([\"ab\", z], R), R == a-[b]-[z].").Success);
        Assert.Equal(1, Count(e, "nl([[1|_]], _)."));
        Assert.Equal(1, Count(e, "nl([p(1)], _)."));
        Assert.Equal(3, Count(e, "nl([_], _)."));
        Assert.False(e.Query("nl([[]], _).").Success);       // the empty list is an atom
        Assert.False(e.Query("nl([\"\"], _).").Success);
        Assert.False(e.Query("nl([z(1)], _).").Success);
        // nd/2, g/2 and tk/2 have none.
        foreach (string goal in new[]
                 {
                     "nd([[1, 2]], _).", "nd([\"ab\"], _).", "g(a, [1, 2]).", "g(a, \"ab\").",
                     "tk([[a]], _).", "tk([\"a\"], _).", "gi(a, \"1\").", "ga(a, \"x\", _).",
                 })
            Assert.False(e.Query(goal).Success, goal);
        // The variable clauses of a bucket take a list as they take any miss.
        Assert.Equal(2, Count(e, "gw(a, [1, 2])."));
        Assert.Equal(2, Count(e, "gw(a, \"ab\")."));
    }

    /// <summary>A bundle stores a table's keys by name, as atoms or as
    /// functors, by the instruction that reads the table. The structure
    /// switch on a path was not among them: its functor ids went raw, and in
    /// another process no key was found. Every call then ran the whole
    /// bucket, and with a miss that fails it would fail.</summary>
    [Theory]
    [InlineData("v([p(X)|T], X-T).\nv([q(X)|T], X-T).\nv([r(X)|T], X-T).\n", (byte)2)]   // functors, on a path
    [InlineData("v([a|T], T).\nv([b|T], T).\nv([c|T], T).\n", (byte)1)]                  // atoms, on a path
    [InlineData("v(a, f(1)).\nv(a, g(2)).\nv(a, h(3)).\nv(b, f(1)).\n", (byte)2)]       // functors, a sibling
    [InlineData("v(a, x, 1).\nv(a, y, 2).\nv(a, z, 3).\nv(b, w, 9).\n", (byte)1)]       // atoms, a sibling
    public void ABundleStoresTheKeysOfANestedTableByName(string source, byte kind)
    {
        var clauses = new Shumway.Compiler.Parsing.ClauseReader(source).ReadAll().ToList();
        var pred = new Shumway.Compiler.Wam.PredicateCompiler().Compile(clauses);
        var kinds = CompiledModuleCodec.InferSwitchTableKinds(pred);
        int nested = Enumerable.Range(0, pred.SwitchTables.Count)
            .Single(i => pred.SwitchTables[i].MissAddress != pred.SwitchTables[i].DefaultAddress);
        Assert.Equal(kind, (byte)kinds[nested]);
    }

    /// <summary>The other fall-back of the same switch: an argument that is
    /// not bound yet can become any key of the bucket, and runs all of it.
    /// The index took a miss for this once and lost the clauses.</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public void InsideABucket_AnUnboundArgumentRunsTheWholeBucket(Mode mode)
    {
        var e = Engine(mode);
        Assert.True(e.Query("use_module(library(coroutining)).").Success);
        Assert.Equal(3, Count(e, "g(a, X)."));
        Assert.Equal(3, Count(e, "ga(a, X, N)."));
        Assert.Equal(3, Count(e, "gi(a, X)."));
        Assert.Equal(4, Count(e, "gw(a, X)."));
        Assert.Equal(3, Count(e, "tk([X|_], _)."));
        Assert.Equal(3, Count(e, "tk(L, _)."));
        Assert.Equal(3, Count(e, "nd([X|_], _)."));
        Assert.Equal(3, Count(e, "nd([_|_], _)."));
        // A variable with a goal frozen on it is as unbound as a plain one.
        Assert.True(e.Query("findall(x, (freeze(X, true), g(a, X)), L), length(L, 3).").Success);
        Assert.True(e.Query("findall(x, (freeze(X, true), gi(a, X)), L), length(L, 3).").Success);
        Assert.True(e.Query("findall(x, (freeze(X, true), tk([X], _)), L), length(L, 3).").Success);
        Assert.True(e.Query("findall(x, (freeze(X, X \\== b), ga(a, _, _), tk([X], _)), L), length(L, 6).").Success);
        // What is there is still found, and alone.
        Assert.Equal(1, Count(e, "g(a, g(X))."));
        Assert.True(e.Query("g(a, h(X)), X == 3.").Success);
        Assert.True(e.Query("ga(a, y, N), N == 2.").Success);
        Assert.True(e.Query("gi(a, 3).").Success);
        Assert.True(e.Query("tk([b, z], R), R == [z].").Success);
        Assert.True(e.Query("nd([q(7), z], R), R == 7-[z].").Success);
    }

    /// <summary>The clauses of the bucket with a variable there catch a miss,
    /// and nothing else does.</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public void InsideABucket_TheVariableClausesCatchAMiss(Mode mode)
    {
        var e = Engine(mode);
        foreach (string goal in new[] { "gw(a, z(9)).", "gw(a, 1).", "gw(a, x).", "gw(a, [1]).", "gw(a, 1.5).", "gw(a, f(1, 2))." })
            Assert.Equal(2, Count(e, goal));
        Assert.Equal(3, Count(e, "gw(a, f(1))."));
        Assert.Equal(3, Count(e, "gw(a, g(2))."));
        Assert.Equal(4, Count(e, "gw(a, X)."));
        Assert.Equal(1, Count(e, "gw(b, k)."));
        Assert.False(e.Query("gw(b, z).").Success);
        Assert.False(e.Query("gw(z, _).").Success);
    }

    /// <summary>A clause with a variable there matches any key: a miss goes
    /// to it, and to nothing else.</summary>
    [Theory]
    [MemberData(nameof(Modes))]
    public void AVariableClauseStillCatchesAMiss(Mode mode)
    {
        var e = Engine(mode);
        foreach (string goal in new[] { "v(z).", "v(1).", "v(1.5).", "v(f(x)).", "v([a]).", "v(\"abc\")." })
            Assert.Equal(1, Count(e, goal));
        Assert.Equal(2, Count(e, "v(a)."));
        Assert.Equal(3, Count(e, "v(X)."));
        // The first argument has the variable clause; the second has none.
        Assert.True(e.Query("m(z, X), X == 2.").Success);
        Assert.Equal(1, Count(e, "m(z, X)."));
        Assert.Equal(2, Count(e, "m(a, X)."));
        Assert.False(e.Query("m(z, 1).").Success);
        Assert.False(e.Query("m(a, 9).").Success);
        Assert.False(e.Query("m(z, 9).").Success);
        Assert.False(e.Query("m(_, a).").Success);
        Assert.True(e.Query("m(X, 3), X == b.").Success);
    }
}
