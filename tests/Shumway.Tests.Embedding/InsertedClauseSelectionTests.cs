using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A clause linked in between two others (the positional assert/2
/// of library(arity_compat), replace/2) in a chain whose calls are selected
/// by key (ADR-041): the clause has its place in clause order among the
/// candidates of a call, a snapshot index built before it is not asked for
/// it, and a place is still found after many insertions at one spot.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class InsertedClauseSelectionTests
{
    // Twelve groups of three by the first argument: group G's clauses are
    // the predicate's clauses 3G-2 to 3G.
    private const string Program = @"
        :- set_prolog_flag(arity_compat, true).
        :- visible t/2.
        fill :- forall(between(1, 12, G), forall(member(V, [a, b, c]), assertz(t(G, V)))).
        of(G, L) :- findall(V, t(G, V), L).
        all(L) :- findall(G-V, t(G, V), L).
        warm :- forall(between(1, 60, _), ( \+ t(_, nope), \+ t(nope, _) )).
        insert_many(0) :- !.
        insert_many(N) :- assert(t(5, N), 14), M is N - 1, insert_many(M).
        replace_many(0) :- !.
        replace_many(N) :-
            recorded_tro(t(_, _), t(5, V), Ref), V \== a, V \== c, !,
            replace(Ref, t(5, r(N))), M is N - 1, replace_many(M).
        ";

    private static PrologEngine Engine()
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 0;   // the chain is the interpreter's
        e.ConsultString(Program);
        return e;
    }

    private static void Holds(PrologEngine e, string goal)
    {
        Assert.True(e.Query(goal).Success, goal);
        // ANTI-VACUITY: the chain took the clause in place.
        Assert.Equal(0, e.ClausesInsertedByRebuild);
    }

    [Theory]
    // Inside its own group.
    [InlineData("assert(t(5, x), 14), of(5, L), L == [a, x, b, c]")]
    // In the middle of another group: before its own group's clauses, and
    // the other group's candidates pass over it.
    [InlineData("assert(t(7, y), 14), of(7, L), L == [y, a, b, c], of(5, M), M == [a, b, c]")]
    // A clause that matches any first argument, among the candidates of each key.
    [InlineData("assert(t(_, any), 14), of(5, L), L == [a, any, b, c], of(4, M), M == [a, b, c, any], "
        + "of(6, N), N == [any, a, b, c]")]
    // The whole predicate, with no key.
    [InlineData("assert(t(5, x), 14), all(L), nth1(13, L, 5-a), nth1(14, L, 5-x), nth1(15, L, 5-b), "
        + "length(L, 37)")]
    public void AClauseInsertedInTheMiddle_IsACandidateAtItsPlace(string goal)
        => Holds(Engine(), "fill, " + goal + ".");

    // The snapshot holds the clause order the chain had when it was built,
    // and the inserted clause is inside it: the call must not go through it.
    [Fact]
    public void ASnapshotBuiltBefore_IsNotAskedForTheInsertedClause()
    {
        bool saved = DynamicCodePatcher.SnapshotsOn, diag = DynamicCodePatcher.DynSelDiag;
        int savedK = DynamicCodePatcher.SnapshotFactor;
        DynamicCodePatcher.SnapshotsOn = true;
        DynamicCodePatcher.SnapshotFactor = 1;
        DynamicCodePatcher.ResetSelCounters(FunctorTable.Intern(AtomTable.Intern("t", permanent: true).Id, 2));
        DynamicCodePatcher.DynSelDiag = true;
        try
        {
            var e = Engine();
            Holds(e, "fill, warm, of(5, Before), Before == [a, b, c], "
                + "assert(t(5, x), 14), of(5, L), L == [a, x, b, c], "
                + @"t(5, x), \+ t(5, nope).");
            // ANTI-VACUITY: the calls before the insertion had built one.
            Assert.True(DynamicCodePatcher.SnapBuilt >= 1, "no snapshot was built");
        }
        finally
        {
            DynamicCodePatcher.DynSelDiag = diag;
            DynamicCodePatcher.SnapshotsOn = saved;
            DynamicCodePatcher.SnapshotFactor = savedK;
        }
    }

    // The table of facts holds its rows in clause order, and the inserted
    // clause is inside it: the predicate is left without the table, until
    // its calls build another.
    [Fact]
    public void ATableOfFactsBuiltBefore_IsNotAskedForTheInsertedClause()
    {
        var e = Engine();
        Holds(e, "fill, warm, of(5, Before), Before == [a, b, c].");
        long answered = e.FactCallsAnswered;
        Holds(e, "of(5, Again), Again == [a, b, c].");
        // ANTI-VACUITY: the table answered before the insertion.
        Assert.True(e.FactCallsAnswered > answered, "no call was answered from a fact table");
        Holds(e, @"assert(t(5, x), 14), of(5, L), L == [a, x, b, c], t(5, x), \+ t(5, nope).");
    }

    // The chain counts its clauses with a body, which says whether a table
    // of facts alone answers the predicate's calls.
    [Fact]
    public void ARuleInsertedInTheMiddle_IsCountedAmongTheRules()
    {
        var e = Engine();
        int Rules() => e.DynChains.Chains[FunctorTable.Intern(AtomTable.Intern("t", permanent: true).Id, 2)].LiveRules;
        Holds(e, "fill.");
        Assert.Equal(0, Rules());
        Holds(e, "assert((t(5, r) :- true), 14), of(5, L), L == [a, r, b, c].");
        Assert.Equal(1, Rules());
        Holds(e, "retract((t(5, r) :- true)), of(5, L), L == [a, b, c].");
        Assert.Equal(0, Rules());
    }

    // Each insertion at one spot halves the room left there: past it the
    // chain is numbered again, and the order holds.
    [Fact]
    public void ManyInsertionsAtOneSpot_KeepTheOrder()
        => Holds(Engine(), "fill, insert_many(70), of(5, L), "
            + "numlist(1, 70, Ns), append([a|Ns], [b, c], L), "
            + "of(4, M), M == [a, b, c], of(6, N), N == [a, b, c].");

    [Fact]
    public void AClauseReplacedManyTimes_StaysAtItsPlace()
        => Holds(Engine(), "fill, replace_many(70), of(5, L), L == [a, r(1), c], "
            + "all(All), length(All, 36), nth1(14, All, 5-r(1)).");

    // The call that runs while the clause is inserted began before it.
    [Fact]
    public void ACallInFlight_DoesNotSeeTheInsertedClause()
        => Holds(Engine(), "fill, findall(V, ( t(5, V), ( V == a -> assert(t(5, x), 14) ; true ) ), During), "
            + "During == [a, b, c], of(5, L), L == [a, x, b, c].");
}
