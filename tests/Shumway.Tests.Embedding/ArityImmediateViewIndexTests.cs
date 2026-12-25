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
        :- dynamic(ix/2).
        ix(1, a). ix(2, a). ix(3, a). ix(4, a). ix(5, a). ix(6, a). ix(7, a). ix(5, b). ix(8, a). ix(9, a).
        warm(0) :- !.
        warm(N) :- ( ix(_, _), fail ; true ), ( ix(3, _), fail ; true ), N1 is N - 1, warm(N1).
        keyed :- warm(40), ix(5, Y), write(Y), write(' '), Y == a, assertz(ix(5, c)), fail.
        keyed.
        unkeyed :- warm(40), ix(X, _), write(X), write(' '), X == 1, assertz(ix(10, z)), fail.
        unkeyed.
        rebuilt :- warm(40), ix(5, Y), write(Y), write(' '), Y == a,
            ( ix(_, a) -> true ; true ), assertz(ix(5, c)), fail.
        rebuilt.
        ";

    private sealed record Run(string Printed, long Calls, long Retired);

    private static Run Printed(string goal, bool arity)
    {
        bool saved = DynamicCodePatcher.SnapshotsOn;
        DynamicCodePatcher.SnapshotsOn = true;
        DynamicCodePatcher.ResetSelCounters(FunctorTable.Intern(AtomTable.Intern("ix", permanent: true).Id, 2));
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

    [Fact]
    public void ACallInAnIndexBuiltAgain_SeesAClauseAddedAtTheEnd()
    {
        var run = Printed("rebuilt", arity: true);
        Assert.Equal("a b c ", run.Printed);
        Assert.True(run.Retired > 0, "the index was not built again");
        Assert.Equal("a b ", Printed("rebuilt", arity: false).Printed);
    }
}
