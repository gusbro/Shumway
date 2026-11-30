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
        t(a). t(b). t(c).
        n(1). n(2). n(3).
        s(f(1)). s(g(2)). s(h(3)).
        l([a]). l([b]). l([c]).
        k(a). k(1). k(b). k(2).
        w(a, 1). w(b, 2). w(c, 3).
        m(a, 1). m(_, 2). m(b, 3).
        v(a). v(b). v(_).
        """;

    private static readonly (string Name, int Arity)[] Predicates =
    {
        ("t", 1), ("n", 1), ("s", 1), ("l", 1), ("k", 1), ("w", 2), ("m", 2), ("v", 1),
    };

    public enum Mode { Tier0, Tier1Wam, Tier1StripWam }

    public static TheoryData<Mode> Modes => new() { Mode.Tier0, Mode.Tier1Wam, Mode.Tier1StripWam };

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
