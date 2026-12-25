using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-015, amendment of 2026-12-07, over the index of ADR-041: under
/// <c>arity_compat</c> a call in the index built over a quiet dynamic
/// predicate's clauses goes on in the chain when the predicate changes, so it
/// sees a clause added at the end; also when the index was built again while
/// the call was in the old one. The tallies say the calls went through an
/// index.</summary>
// The snapshot switch and the tallies are the process's.
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class ArityImmediateViewIndexTests
{
    private const string Program = @"
        :- use_module(library(arity_compat)).
        :- dynamic(ix/2).
        ix(1, a). ix(2, a). ix(3, a). ix(4, a). ix(5, a). ix(6, a). ix(7, a). ix(5, b). ix(8, a). ix(9, a).
        warm(0) :- !.
        warm(N) :- ( ix(_, _), fail ; true ), ( ix(3, _), fail ; true ), N1 is N - 1, warm(N1).
        keyed :- warm(40), ix(5, Y), write(Y), write(' '), Y == a, assertz(ix(5, c)), fail.
        keyed.
        unkeyed :- warm(40), ix(X, _), write(X), write(' '), X == 1, assertz(ix(10, z)), fail.
        unkeyed.
        rebuilt :- warm(40), ix(5, Y), write(Y), write(' '), Y == a,
            assert(ix(77, z), 3), warm(40), assertz(ix(5, c)), fail.
        rebuilt.
        after_first :- warm(40), ( ix(_, b), fail ; true ), ix(5, Y), write(Y), write(' '), fail.
        after_first.
        :- dynamic(sx/2).
        sx(p(1), 1). sx(p(2), 2). sx(k1, 0). sx(k2, 0). sx(k3, 0). sx(k4, 0). sx(k5, 0). sx(k6, 0). sx(k7, 0).
        warm_sub(0) :- !.
        warm_sub(N) :- ( sx(p(2), _), fail ; true ), ( sx(k3, _), fail ; true ), N1 is N - 1, warm_sub(N1).
        sub :- warm_sub(200), sx(p(1), X), write(X), write(' '), X < 4, assertz(sx(p(1), 4)), fail.
        sub.
        :- dynamic(fx/2).
        fx(a, 1). fx(1.5, 2). fx(k1, 0). fx(k2, 0). fx(k3, 0). fx(k4, 0). fx(k5, 0). fx(k6, 0). fx(k7, 0).
        warm_float(0) :- !.
        warm_float(N) :- ( fx(_, 0), fail ; true ), ( fx(k5, _), fail ; true ), N1 is N - 1, warm_float(N1).
        float_after :- warm_float(40), fx(a, X), write(X), write(' '), X < 4, assertz(fx(a, 4)), fail.
        float_after.
        warm_second(0) :- !.
        warm_second(N) :- ( ix(_, b), fail ; true ), N1 is N - 1, warm_second(N1).
        second :- warm_second(40), ix(X, b), write(X), write(' '), X == 5, assertz(ix(11, b)), fail.
        second.
        second_later :- warm_second(40), set_prolog_flag(arity_compat, true),
            ix(X, b), write(X), write(' '), X == 5, assertz(ix(11, b)), fail.
        second_later.
        ";

    private sealed record Run(string Printed, long Calls, long Retired);

    private static Run Printed(string goal, bool arity, string held = "ix")
    {
        bool saved = DynamicCodePatcher.SnapshotsOn;
        DynamicCodePatcher.SnapshotsOn = true;
        DynamicCodePatcher.ResetSelCounters(FunctorTable.Intern(AtomTable.Intern(held, permanent: true).Id, 2));
        DynamicCodePatcher.DynSelDiag = true;
        try
        {
            var output = new StringWriter();
            var e = new PrologEngine { Out = output, Warnings = new StringWriter(), Error = new StringWriter() };
            e.IlPromotion.Threshold = 0;
            // The index is the subject: a fact table answers before it.
            e.FactTables = false;
            if (arity) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
            e.ConsultString(Program);
            Assert.True(e.Query(goal + ".").Success, goal);
            return new Run(output.ToString(), DynamicCodePatcher.SnapCalls, DynamicCodePatcher.SnapRetired);
        }
        finally
        {
            DynamicCodePatcher.DynSelDiag = false;
            DynamicCodePatcher.SnapshotsOn = saved;
        }
    }

    [Theory]
    [InlineData("keyed", "a b c ", "a b ")]
    [InlineData("unkeyed", "1 2 3 4 5 6 7 5 8 9 10 ", "1 2 3 4 5 6 7 5 8 9 ")]
    public void ACallInTheIndex_SeesAClauseAddedAtTheEnd(string goal, string arity, string standard)
    {
        var run = Printed(goal, arity: true);
        Assert.Equal(arity, run.Printed);
        Assert.True(run.Calls > 0, "no call went through the index");
        Assert.Equal(standard, Printed(goal, arity: false).Printed);
    }

    // A call bound in its second argument alone: under the flag the index
    // reads the first argument, so the call walks the clauses and leaves the
    // choice point Arity/Prolog32 leaves, which leads to the clause added.
    [Fact]
    public void ACallBoundInAnotherArgument_IsNotIndexedByIt()
    {
        var run = Printed("second", arity: true);
        Assert.Equal("5 11 ", run.Printed);
        var standard = Printed("second", arity: false);
        Assert.Equal("5 ", standard.Printed);
        // ANTI-VACUITY: without the flag the calls went through an index.
        Assert.True(standard.Calls > 0, "no call went through the index");
    }

    // The index keys a structure by its functor alone under the flag: two
    // clauses of one functor are both the call's. And a call that binds
    // another argument does not have the index built again.
    [Fact]
    public void TheIndex_ReadsTheFirstArgumentsFunctorAlone()
    {
        var run = Printed("sub", arity: true, held: "sx");
        Assert.Equal("1 4 ", run.Printed);
        Assert.True(run.Calls > 0, "no call went through the index");
        Assert.Equal("1 ", Printed("sub", arity: false, held: "sx").Printed);

        var bound = Printed("after_first", arity: true);
        Assert.Equal("a b ", bound.Printed);
        Assert.True(bound.Calls > 0, "no call went through the index");
        Assert.Equal(0, bound.Retired);
    }

    // The index tries a clause with a float for every call, so under the
    // flag such a predicate has none, and the chain selects its clauses.
    [Fact]
    public void APredicateWithAFloatFirstArgument_HasNoIndexUnderTheFlag()
    {
        var run = Printed("float_after", arity: true, held: "fx");
        Assert.Equal("1 ", run.Printed);
        Assert.Equal(0, run.Calls);
        var standard = Printed("float_after", arity: false, held: "fx");
        Assert.Equal("1 ", standard.Printed);
        // ANTI-VACUITY: without the flag the calls went through an index.
        Assert.True(standard.Calls > 0, "no call went through the index");
    }

    // The flag set by a goal, with the index built before it.
    [Fact]
    public void AnIndexBuiltBeforeTheFlag_IsNotAskedUnderIt()
    {
        var run = Printed("second_later", arity: false);
        Assert.Equal("5 11 ", run.Printed);
        Assert.True(run.Calls > 0, "no call went through the index before the flag");
    }

    [Fact]
    public void ACallInAnIndexBuiltAgain_SeesAClauseAddedAtTheEnd()
    {
        var run = Printed("rebuilt", arity: true);
        Assert.Equal("a b c ", run.Printed);
        Assert.True(run.Retired > 0, "the index was not built again");
        Assert.Equal("a b ", Printed("rebuilt", arity: false).Printed);
    }
}
