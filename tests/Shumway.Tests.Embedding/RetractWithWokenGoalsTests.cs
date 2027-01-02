using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A clause leaves the database only when the goals its match wakes
/// have succeeded, for retract/1 and retractall/1 alike; and retractall/1
/// removes in one pass, facts and rules together, what wakes nothing.</summary>
public sealed class RetractWithWokenGoalsTests
{
    private const string Program = @"
        :- use_module(library(freeze)).
        :- use_module(library(dif)).
        :- dynamic p/1, q/2, seen/1.
        set :- retractall(p(_)), retractall(seen(_)), assertz(p(1)), assertz(p(2)), assertz(p(3)).
        left(L) :- findall(X, p(X), L).
        all(X, L) :- findall(X, retract(p(X)), L).
        note(X) :- assertz(seen(X)).
        noted(L) :- findall(X, seen(X), L).
        second(Y) :- freeze(X, note(X)), Z = k(X), retract(p(X)), X > 1, !, Z = k(Y).
        ";

    private static PrologEngine Engine(int threshold, string program = Program)
    {
        var engine = new PrologEngine { Error = TextWriter.Null };
        engine.IlPromotion.BackgroundCompilation = false;
        engine.IlPromotion.Threshold = threshold;
        engine.ConsultString(program);
        return engine;
    }

    [Theory]
    // A goal that fails keeps the clause.
    [InlineData("freeze(X, X =:= 2), retractall(p(X))", "[1,3]")]
    [InlineData("dif(X, 2), retractall(p(X))", "[2]")]
    [InlineData("freeze(X, X =:= 2), all(X, L), L == [2]", "[1,3]")]
    [InlineData("dif(X, 2), all(X, L), L == [1,3]", "[2]")]
    [InlineData("freeze(X, fail), \\+ retract(p(X))", "[1,2,3]")]
    [InlineData("freeze(X, fail), ( retract(p(X)) -> fail ; true )", "[1,2,3]")]
    // So does one that throws.
    [InlineData("freeze(X, throw(oops)), catch(retract(p(X)), oops, true)", "[1,2,3]")]
    [InlineData("freeze(X, throw(oops)), catch(retractall(p(X)), oops, true)", "[1,2,3]")]
    // The clause is there while they run, and before a cut commits it is not.
    [InlineData("freeze(X, p(1)), once(retract(p(X))), X == 1", "[2,3]")]
    [InlineData("freeze(X, X > 1), once(retract(p(X))), X == 2", "[1,3]")]
    // A goal that removes the clause itself, or another.
    [InlineData("freeze(X, retract(p(1))), all(X, L), L == [1]", "[2,3]")]
    [InlineData("freeze(X, ( X =:= 1 -> retract(p(2)) ; true )), all(X, L), L == [1,2,3]", "[]")]
    // Each solution of a woken goal is a solution of the retract.
    [InlineData("freeze(X, member(_, [a,b])), all(X, L), L == [1,1,2,2,3,3]", "[]")]
    // The goals run clause by clause, in order, and before a comparison.
    [InlineData("freeze(X, note(X)), retractall(p(X)), noted(T), T == [1,2,3]", "[]")]
    [InlineData("freeze(X, note(X)), ( retract(p(X)), X > 1 -> true ), X == 2, noted(T), T == [1,2]", "[3]")]
    [InlineData("second(Y), Y == 2, noted(T), T == [1,2]", "[3]")]
    // An attributed variable that meets a variable of the clause wakes nothing.
    [InlineData("assertz(p(_)), freeze(X, fail), retractall(p(X))", "[1,2,3]")]
    public void AClauseGoesOnlyWhenTheGoalsItWakesSucceed(string goal, string left)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var engine = Engine(threshold);
            for (int round = 0; round < 3; round++)
                Assert.True(engine.Query($"set, {goal}, left(Left), Left == {left}.").Success,
                    $"threshold {threshold}, round {round}");
        }
    }

    [Theory]
    [InlineData("q(1, _)", "[2-b,2-c]")]
    [InlineData("q(_, b)", "[1-a,1-f(z),2-c]")]
    [InlineData("q(1, a)", "[1-b,1-f(z),2-b,2-c]")]
    [InlineData("q(_, f(_))", "[1-a,1-b,2-b,2-c]")]
    [InlineData("q(3, _)", "[1-a,1-b,1-f(z),2-b,2-c]")]
    [InlineData("q(_, _)", "[]")]
    [InlineData("user:q(1, _)", "[2-b,2-c]")]
    [InlineData("user:q(_, _)", "[]")]
    public void RetractAll_RemovesWhatMatches(string head, string left)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var engine = Engine(threshold);
            for (int round = 0; round < 3; round++)
            {
                Assert.True(engine.Query(
                    "assertz(q(1, a)), assertz(q(1, b)), assertz((q(1, f(Z)) :- Z = z)), assertz(q(2, b)), "
                    + $"assertz((q(2, c) :- true)), retractall({head}), findall(X-Y, q(X, Y), L), L == {left}.").Success);
                // In the next query too, and the predicate takes clauses still.
                Assert.True(engine.Query($"findall(X-Y, q(X, Y), L), L == {left}.").Success);
                Assert.True(engine.Query("retractall(q(_, _)), \\+ q(_, _), assertz(q(9, i)), q(9, I), I == i, "
                    + "retractall(q(9, i)), \\+ q(_, _).").Success);
            }
        }
    }

    [Theory]
    [InlineData("q(X, X)", "[1-2]")]
    [InlineData("q(f(X), X)", "[1-1,1-2]")]
    public void RetractAll_WithASharedVariable(string head, string left)
    {
        var engine = Engine(0);
        Assert.True(engine.Query("assertz(q(1, 1)), assertz(q(1, 2)), assertz(q(_, 7)), "
            + $"retractall({head}), retractall(q(7, 7)), findall(X-Y, q(X, Y), L), L == {left}.").Success);
    }

    // A goal that walks the predicate keeps the clauses it began with,
    // whether all go or some.
    [Theory]
    [InlineData("p(_)", "[]")]
    [InlineData("p(2)", "[1,3]")]
    public void RetractAll_UnderAGoalThatWalksThePredicate(string head, string left)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var engine = Engine(threshold);
            Assert.True(engine.Query(
                $"set, findall(X, ( p(X), ( X == 1 -> retractall({head}) ; true ) ), L), L == [1,2,3], "
                + $"left(Left), Left == {left}.").Success);
            // And an enumeration by retract/1 its view.
            Assert.True(engine.Query(
                $"set, findall(X, ( retract(p(X)), ( X == 1 -> retractall({head}) ; true ) ), L), L == [1,2,3], "
                + "left([]).").Success);
        }
    }

    [Fact]
    public void RetractAll_OfSingleSidedRules()
    {
        var engine = Engine(0, @"
            :- dynamic s/1.
            s(1) => true.
            s(X), X > 5 => true.
            s(_) => fail.
            ");
        Assert.True(engine.Query("s(1), s(9), \\+ s(2).").Success);
        // Its rules are not the database's to remove, and it says so.
        Assert.True(engine.Query("catch(( retractall(s(_)), fail ), "
            + "error(permission_error(modify, static_procedure, s/1), _), true), s(1).").Success);
    }

    // Once a pass, not once a clause.
    [Fact]
    public void RetractAll_IsOneChangeOfTheDatabase()
    {
        var engine = Engine(0);
        Assert.True(engine.Query("findall(x, ( between(1, 400, I), assertz(q(I, I)), assertz(p(I)) ), _).").Success);
        long before = engine.PersistentMutationsSinceCompact;
        Assert.True(engine.Query("retractall(q(_, _)).").Success);
        Assert.True(engine.Query("retractall(p(5)).").Success);
        Assert.Equal(before + 2, engine.PersistentMutationsSinceCompact);
        Assert.True(engine.Query("\\+ q(_, _), findall(X, p(X), L), length(L, 399).").Success);
    }
}
