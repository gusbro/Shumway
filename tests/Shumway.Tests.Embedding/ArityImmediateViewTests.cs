using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-015, amendment of 2026-12-07: under <c>arity_compat</c> a call
/// sees each clause of a dynamic predicate as it is when the call reaches it,
/// on Tier-0 and on Tier-1. A clause added at the end is seen, one added at the
/// front is not, one removed is not, and the clause a call tries next is fixed
/// when it reaches the one before, by its first argument. Without the mode the
/// same programs keep the logical update view.</summary>
public sealed class ArityImmediateViewTests
{
    private const string Program = @"
        :- use_module(library(arity_compat)).

        :- dynamic(s/1).
        s(1). s(2).
        grow :- s(X), write(X), write(' '), X < 4, Y is X + 2, assertz(s(Y)), fail.
        grow.

        :- dynamic(p/1).
        p(1).
        single :- p(X), write(X), write(' '), X < 3, Y is X + 1, assertz(p(Y)), fail.
        single.

        :- dynamic(m/1).
        m(1). m(2).
        last :- m(X), write(X), write(' '), X == 2, assertz(m(3)), fail.
        last.

        :- dynamic(q/2).
        q(a, 1). q(b, 1).
        keyed :- q(a, X), write(X), write(' '), X < 3, Y is X + 1, assertz(q(a, Y)), fail.
        keyed.

        :- dynamic(h/1).
        h(1). h(2).
        front :- h(X), write(X), write(' '), X == 1, asserta(h(0)), fail.
        front.

        :- dynamic(d/1).
        d(1). d(2). d(3).
        removed :- d(X), write(X), write(' '), X == 1, retract(d(2)), fail.
        removed.

        :- dynamic(r/1).
        r(1). r(2). r(3).
        retracting :- retract(r(X)), write(X), write(' '), X == 1, assertz(r(4)), fail.
        retracting.

        :- dynamic(e/1).
        e(1).
        retract_last :- retract(e(X)), write(X), write(' '), X < 3, Y is X + 1, assertz(e(Y)), fail.
        retract_last.

        :- dynamic(c/1).
        c(1). c(2).
        clauses :- clause(c(X), true), write(X), write(' '), X < 3, Y is X + 1, assertz(c(Y)), fail.
        clauses.

        :- dynamic(k/1).
        k(1). k(2).
        refs :- clause(k(X), true, _), write(X), write(' '), X < 3, Y is X + 1, assertz(k(Y)), fail.
        refs.

        :- dynamic(g/1).
        g(1). g(2).
        recs :- recorded(g(_), g(X), _), write(X), write(' '), X < 3, Y is X + 1, assertz(g(Y)), fail.
        recs.

        :- dynamic(u/1).
        u(1). u(2).
        qualified :- clause(user:u(X), true), write(X), write(' '), X < 3, Y is X + 1, assertz(u(Y)), fail.
        qualified.

        :- dynamic(j/2).
        j(1, a). j(2, a). j(3, a). j(4, a). j(5, a). j(6, a). j(7, a). j(8, a). j(9, a). j(10, a). j(5, b).
        hot(0) :- !.
        hot(N) :- ( j(_, _), fail ; true ), ( j(3, _), fail ; true ), N1 is N - 1, hot(N1).
        laid :- j(X, _), write(X), write(' '), X == 1, assertz(j(11, z)), fail.
        laid.
        rebuilt :- j(X, _), write(X), write(' '), X == 1, assertz(j(foo, z)), assertz(j(11, z)), fail.
        rebuilt.
        rebuilt_keyed :- j(5, Y), write(Y), write(' '), Y == a, assertz(j(foo, z)), assertz(j(5, c)), fail.
        rebuilt_keyed.
        rebuilt_removed :- j(X, _), write(X), write(' '), X == 1, assertz(j(foo, z)), retract(j(3, a)), fail.
        rebuilt_removed.
        rebuilt_after_removed :- j(X, _), write(X), write(' '), X == 1, retract(j(2, a)), assertz(j(foo, z)), fail.
        rebuilt_after_removed.
        rebuilt_keyed_removed :- j(5, Y), write(Y), write(' '), Y == a,
            retract(j(5, b)), assertz(j(foo, z)), assertz(j(5, c)), fail.
        rebuilt_keyed_removed.
        removed_then_added :- j(5, Y), write(Y), write(' '), Y == a, retract(j(5, b)), assertz(j(5, c)), fail.
        removed_then_added.
        placed :- j(X, _), write(X), write(' '), X == 1, assert(j(12, y), 3), fail.
        placed.
        replaced_next_laid :- j(X, _), write(X), write(' '), X == 1,
            clause(j(2, a), true, R), replace(R, j(77, a)), fail.
        replaced_next_laid.

        :- dynamic(v/1).
        v(1). v(2).
        next_removed :- v(X), write(X), write(' '), X == 1, retract(v(2)), assertz(v(3)), fail.
        next_removed.

        :- dynamic(n/1).
        n(1). n(2). n(3).
        ahead :- n(X), write(X), write(' '), X == 1, assert(n(9), 3), fail.
        ahead.
        right_after :- n(X), write(X), write(' '), X == 1, assert(n(8), 2), fail.
        right_after.

        :- dynamic(r2/1).
        r2(1). r2(2). r2(3).
        replaced :- r2(X), write(X), write(' '), X == 1, clause(r2(3), true, R), replace(R, r2(7)), fail.
        replaced.

        :- dynamic(r3/1).
        r3(1). r3(2). r3(3).
        replaced_next :- r3(X), write(X), write(' '), X == 1, clause(r3(2), true, R), replace(R, r3(7)), fail.
        replaced_next.

        warm :- ( s(_), fail ; true ), ( d(_), fail ; true ), ( h(_), fail ; true ),
            ( n(_), fail ; true ), ( r2(_), fail ; true ), ( v(_), fail ; true ),
            ( r3(_), fail ; true ).
        ";

    private static int Fid(string name, int arity)
        => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    // Tier-0, or Tier-1 with each predicate compiled at its first call.
    private static (PrologEngine Engine, StringWriter Out) Engine(string tier, bool arity)
    {
        var output = new StringWriter();
        var e = new PrologEngine { Out = output, Warnings = new StringWriter(), Error = new StringWriter() };
        if (tier == "interpreted") e.IlPromotion.Threshold = 0;
        else
        {
            e.IlPromotion.Threshold = 1;
            e.IlPromotion.BackgroundCompilation = false;
        }
        if (arity) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(Program);
        Assert.True(e.Query("warm.").Success);
        if (tier == "compiled")
            foreach (var name in new[] { "s", "d", "h", "n", "r2", "v", "r3" })
                Assert.True(e.IlPromotion.IsPromoted(Fid(name, 1)), $"{name}/1 was not compiled");
        return (e, output);
    }

    private static string Printed(PrologEngine e, StringWriter output, string goal)
    {
        output.GetStringBuilder().Clear();
        Assert.True(e.Query(goal + ".").Success, goal);
        return output.ToString();
    }

    private static void Prints(string tier, string goal, string arity, string standard)
    {
        var (a, aOut) = Engine(tier, arity: true);
        Assert.Equal(arity, Printed(a, aOut, goal));
        var (s, sOut) = Engine(tier, arity: false);
        Assert.Equal(standard, Printed(s, sOut, goal));
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    public void AClauseAddedAtTheEnd_IsSeenByTheCallRunning(string tier)
        => Prints(tier, "grow", arity: "1 2 3 4 5 ", standard: "1 2 ");

    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    public void TheNextClause_IsFixedWhenTheCallReachesTheOneBefore(string tier)
    {
        var (e, output) = Engine(tier, arity: true);
        Assert.Equal("1 ", Printed(e, output, "single"));
        Assert.Equal("1 2 ", Printed(e, output, "last"));
        Assert.Equal("1 ", Printed(e, output, "keyed"));
        Assert.Equal("1 ", Printed(e, output, "retract_last"));
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    public void AClauseAddedAtTheFront_IsNotSeen(string tier)
        => Prints(tier, "front", arity: "1 2 ", standard: "1 2 ");

    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    public void ARemovedClause_IsNotSeen(string tier)
        => Prints(tier, "removed", arity: "1 3 ", standard: "1 2 3 ");

    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    public void RetractAndClause_SeeEachClauseAsItIs(string tier)
    {
        Prints(tier, "retracting", arity: "1 2 3 4 ", standard: "1 2 3 ");
        Prints(tier, "clauses", arity: "1 2 2 3 3 ", standard: "1 2 ");
        Prints(tier, "refs", arity: "1 2 2 3 3 ", standard: "1 2 ");
        Prints(tier, "qualified", arity: "1 2 2 3 3 ", standard: "1 2 ");
        Prints(tier, "recs", arity: "1 2 2 3 3 ", standard: "1 2 ");
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    public void TheMode_TakesEffectAtTheNextCall(string tier)
    {
        var (e, output) = Engine(tier, arity: false);
        Assert.Equal("1 2 3 4 5 ", Printed(e, output, "set_prolog_flag(arity_compat, true), grow"));
        Assert.Equal("1 2 3 ", Printed(e, output, "set_prolog_flag(arity_compat, false), removed"));
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    public void AClausePutBetweenTwoOthers_IsSeenWhenTheCallHasNotReachedTheOneBefore(string tier)
    {
        Prints(tier, "ahead", arity: "1 2 9 3 ", standard: "1 2 3 ");
        Prints(tier, "replaced", arity: "1 2 7 ", standard: "1 2 3 ");
        Prints(tier, "replaced_next", arity: "1 7 3 ", standard: "1 2 3 ");
        var (e, output) = Engine(tier, arity: true);
        Assert.Equal("1 2 3 ", Printed(e, output, "right_after"));
    }

    // j/2 laid out indexed by its calls on Tier-0, at the next query; then
    // compiled when asked.
    private static (PrologEngine Engine, StringWriter Out) Laid(string tier, bool arity)
    {
        var (e, output) = Engine("interpreted", arity);
        Assert.True(e.Query("hot(40).").Success);
        Assert.True(e.JitIndexing.IsHot(Fid("j", 2)), "j/2 is not laid out indexed");
        if (tier == "compiled")
        {
            e.IlPromotion.Threshold = 1;
            e.IlPromotion.BackgroundCompilation = false;
            Assert.True(e.Query("j(_, _), !.").Success);
            Assert.True(e.IlPromotion.IsPromoted(Fid("j", 2)), "j/2 was not compiled");
        }
        return (e, output);
    }

    // Its entry stays linked, and leads to the clauses after it.
    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    public void AClauseRemovedWhenTheCallTriesItNext_LeadsToAClauseAddedAfter(string tier)
    {
        Prints(tier, "next_removed", arity: "1 3 ", standard: "1 2 ");
        var (a, aOut) = Laid(tier, arity: true);
        Assert.Equal("a c ", Printed(a, aOut, "removed_then_added"));
        var (s, sOut) = Laid(tier, arity: false);
        Assert.Equal("a b ", Printed(s, sOut, "removed_then_added"));
    }

    [Theory]
    [InlineData("interpreted")]
    [InlineData("compiled")]
    public void ACall_OverAPredicateLaidOutIndexed_SeesAClauseAddedAtTheEnd(string tier)
    {
        var (e, output) = Laid(tier, arity: true);
        Assert.Equal("1 2 3 4 5 6 7 8 9 10 5 11 ", Printed(e, output, "laid"));
    }

    // A first argument of a kind the indexed layout has no switch for, and a
    // clause put between two others, have the predicate built again while
    // the call is in its old code.
    [Theory]
    [InlineData("interpreted", "rebuilt", "1 2 3 4 5 6 7 8 9 10 5 foo 11 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("interpreted", "rebuilt_keyed", "a b c ", "a b ")]
    [InlineData("interpreted", "rebuilt_removed", "1 2 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("interpreted", "rebuilt_after_removed", "1 3 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("interpreted", "rebuilt_keyed_removed", "a c ", "a b ")]
    [InlineData("interpreted", "placed", "1 2 12 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("interpreted", "replaced_next_laid", "1 77 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("compiled", "rebuilt", "1 2 3 4 5 6 7 8 9 10 5 foo 11 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("compiled", "rebuilt_keyed", "a b c ", "a b ")]
    [InlineData("compiled", "rebuilt_removed", "1 2 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("compiled", "rebuilt_after_removed", "1 3 4 5 6 7 8 9 10 5 foo ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("compiled", "rebuilt_keyed_removed", "a c ", "a b ")]
    [InlineData("compiled", "placed", "1 2 12 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    [InlineData("compiled", "replaced_next_laid", "1 77 3 4 5 6 7 8 9 10 5 ", "1 2 3 4 5 6 7 8 9 10 5 ")]
    public void ACallInAPredicateBuiltAgain_GoesOnInTheNewCode(string tier, string goal, string arity,
        string standard)
    {
        var (a, aOut) = Laid(tier, arity: true);
        long rebuilds = a.ChainViewRebuilds;
        Assert.Equal(arity, Printed(a, aOut, goal));
        Assert.True(a.ChainViewRebuilds > rebuilds, "j/2 was not built again");
        var (s, sOut) = Laid(tier, arity: false);
        Assert.Equal(standard, Printed(s, sOut, goal));
    }
}
