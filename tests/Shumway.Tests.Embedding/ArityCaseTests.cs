using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Arity's <c>case/1</c> under arity_compat: the action of the first
/// condition that holds, committed to that condition; with none the default
/// after the bar, or success. Written in a clause it is compiled as the
/// if-then-else chain; a list built as the program runs goes to the
/// library's predicate.</summary>
public sealed class ArityCaseTests
{
    private const string Program = @"
        :- set_prolog_flag(arity_compat, true).
        :- public size/2, pick/1, run/2, later/2, nested/2, built/2.
        :- visible n/1.
        n(1). n(2). n(3).
        size(X, S) :- case([X > 20 -> S = large, X > 10 -> S = medium | S = small]).
        pick(X) :- case([true -> n(X)]).
        run(Which, T) :- with_output_to(atom(T), ( go(Which) -> write(' yes') ; write(' no') )).
        go(none) :- case([fail -> write(a)]).
        go(default) :- case([fail -> write(a) | write(d)]).
        go(committed) :- case([n(X) -> (write(X), X > 1)]).
        go(first) :- case([fail -> write(a), true -> write(b), true -> write(c)]).
        go(action_fails) :- case([true -> fail, true -> write(b)]).
        go(default_fails) :- case([fail -> write(a) | (write(d), fail)]).
        go(empty) :- case([]).
        go(not_a_branch) :- case([n(9) -> write(a), write(z)]).
        go(effects) :- case([(write(p), fail) -> write(a), write(q) -> write(b) | write(d)]).
        go(prefix) :- case [n(2) -> write(k)].
        later(X, S) :- case([X > 2 -> S = many | S = few]), !.
        nested(X, S) :- ifthenelse(X > 0, case([X > 5 -> S = big | S = little]), S = none).
        built(Which, T) :- cases(Which, L), with_output_to(atom(T), ( case(L) -> write(' yes') ; write(' no') )).
        cases(one, [n(5) -> write(a), n(2) -> write(b) | write(d)]).
        cases(two, [n(5) -> write(a) | write(d)]).
        cases(three, [write(z)]).
        cases(four, []).
        ";

    private static PrologEngine Engine(int threshold)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.BackgroundCompilation = false;
        e.IlPromotion.Threshold = threshold;
        e.ConsultString(Program);
        return e;
    }

    private static string Text(PrologEngine e, string goal)
    {
        string answer = "";
        for (int round = 0; round < 3; round++)
        {
            var r = e.Query(goal + ".");
            answer = r.Success ? r["T"]!.ToString()!.Trim('\'') : "fails";
        }
        return answer;
    }

    [Theory]
    [InlineData("none", " yes")]
    [InlineData("default", "d yes")]
    [InlineData("committed", "1 no")]
    [InlineData("first", "b yes")]
    [InlineData("action_fails", " no")]
    [InlineData("default_fails", "d no")]
    [InlineData("empty", " yes")]
    [InlineData("not_a_branch", " no")]
    [InlineData("effects", "pqb yes")]
    [InlineData("prefix", "k yes")]
    public void ACaseWrittenInAClause(string which, string expected)
    {
        foreach (int threshold in new[] { 0, 1 })
            Assert.Equal(expected, Text(Engine(threshold), $"run({which}, T)"));
    }

    [Theory]
    [InlineData("one", "b yes")]
    [InlineData("two", "d yes")]
    [InlineData("three", " no")]
    [InlineData("four", " yes")]
    public void ACaseBuiltAsTheProgramRuns(string which, string expected)
    {
        foreach (int threshold in new[] { 0, 1 })
            Assert.Equal(expected, Text(Engine(threshold), $"built({which}, T)"));
    }

    [Fact]
    public void TheChosenBranchBinds_AndItsActionMayBeRetried()
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var e = Engine(threshold);
            Assert.True(e.Query("size(25, A), A == large, size(15, B), B == medium, size(3, C), C == small.").Success);
            Assert.True(e.Query("findall(X, pick(X), L), L == [1, 2, 3].").Success);
            Assert.True(e.Query("later(3, A), A == many, later(1, B), B == few.").Success);
            Assert.True(e.Query("nested(9, A), A == big, nested(2, B), B == little, nested(0, C), C == none.").Success);
        }
    }

    // A term that is no goal is left as it is.
    [Fact]
    public void ACaseThatIsData_IsNotTouched()
    {
        var e = Engine(0);
        Assert.True(e.Query("X = case([a -> b]), X =.. [case, [(a -> b)]].").Success);
    }
}
