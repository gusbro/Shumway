using System.IO;
using System.Text;
using Shumway.Embedding;
using Xunit;
using Xunit.Abstractions;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-041, amendment: a call to a dynamic predicate that several
/// clauses could match goes from one candidate to the next and tries no other
/// clause, where it used to run the chain from its head. A table built with
/// assertz and grouped by its first argument is all such calls, and each of
/// them walked the whole table.
///
/// <para>What a call costs is counted and not timed: the selector's own
/// tallies say how many candidates a call was sent to, the same number on
/// every runtime. The predicate is built and called in one query, so the
/// indexed recompile, which happens at a query's setup, never reaches it.</para></summary>
// The iteration is switched off and on, and the tallies are the process's.
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class DynamicChainCandidateTests(ITestOutputHelper o)
{
    private static int GFid
        => Shumway.Core.FunctorTable.Intern(Shumway.Core.AtomTable.Intern("g", permanent: true).Id, 2);

    private const string Table = """
        :- dynamic(g/2).
        :- dynamic(m/2).
        % Twenty groups of a hundred, a group after the other.
        mk :- between(1, 20, I), between(1, 100, J), assertz(g(I, J)), fail.
        mk.
        mix :- assertz(m(1, a)), assertz(m(_, w1)), assertz(m(1, b)), assertz(m(2, c)),
               assertz(m(_, w2)), assertz(m(1, d)), asserta(m(1, z)), asserta(m(_, w0)).
        """;

    // Tier-0: the selector is the interpreter's.
    private static PrologEngine Engine(string program = Table)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.Threshold = 0;
        e.ConsultString(program);
        return e;
    }

    // A table of its own for each goal, built in the query that calls it.
    private static bool Holds(string goal) => Engine().Query($"mk, mix, {goal}").Success;

    private static (long Many, long Next, long Last, long Sole, long None, long Declined, long Lookups) Tally(
        string goal, bool succeeds = true)
    {
        var e = Engine();
        Assert.True(e.Query("mk.").Success);
        DynamicCodePatcher.ResetSelCounters(GFid);
        DynamicCodePatcher.DynSelDiag = true;
        try { Assert.Equal(succeeds, e.Query(goal).Success); }
        finally { DynamicCodePatcher.DynSelDiag = false; }
        return (DynamicCodePatcher.SelMany, DynamicCodePatcher.SelNext, DynamicCodePatcher.SelLast,
            DynamicCodePatcher.SelSole, DynamicCodePatcher.SelNone, DynamicCodePatcher.SelDeclined,
            DynamicCodePatcher.SelLookups);
    }

    private static T WithCandidates<T>(bool on, Func<T> body)
    {
        bool saved = DynamicCodePatcher.IterateCandidates;
        DynamicCodePatcher.IterateCandidates = on;
        try { return body(); }
        finally { DynamicCodePatcher.IterateCandidates = saved; }
    }

    [Fact]
    public void ACallTriesItsCandidates_AndNoOtherClause()
    {
        // The last of a group of a hundred, in a table of two thousand:
        // entered at the first candidate with the second for its alternative,
        // moved on to each of the other ninety-eight, and the hundredth found
        // none left.
        var last = Tally("g(7, 100).");
        Assert.Equal((1L, 98L, 1L), (last.Many, last.Next, last.Last));
        Assert.Equal(0L, last.Declined);

        // A member the group has not: its hundred candidates, and no more.
        var absent = Tally("g(7, 0).", succeeds: false);
        Assert.Equal((1L, 98L, 1L), (absent.Many, absent.Next, absent.Last));

        // A key no clause has: no candidate at all.
        var none = Tally("g(99, _).", succeeds: false);
        Assert.Equal((0L, 0L, 1L), (none.Many, none.Next, none.None));

        // The first of a group: one candidate entered, none tried after it.
        var first = Tally("g(7, 1), !.");
        Assert.Equal((1L, 0L, 0L), (first.Many, first.Next, first.Last));
    }

    [Fact]
    public void AWalkResumesAtTheEntryItWasSentTo_WithoutTheMap()
    {
        // Each of the ninety-eight resumptions is the entry the selection had
        // just sent the choice point to.
        var walk = Tally("g(7, 100).");
        Assert.Equal((98L, 0L), (walk.Next, walk.Lookups));

        // Guards it: a walk of g(3, _) resumed after each solution of the
        // inner walk of g(4, _) finds its entry in the map, and its answers
        // are still the group's, in order.
        var nested = Tally("findall(A-B, (g(3, A), A < 4, g(4, B), B < 3), L), "
            + "L == [1-1, 1-2, 2-1, 2-2, 3-1, 3-2].");
        Assert.True(nested.Lookups > 0, "the outer walk never resumed after the inner one");
    }

    // Guards the test above: with the iteration off such a call is handed
    // back to the chain, as before.
    [Fact]
    public void WithTheIterationOff_ACallOfSeveralCandidatesRunsTheChain()
    {
        WithCandidates(false, () =>
        {
            var last = Tally("g(7, 100).");
            Assert.Equal((0L, 0L, 0L), (last.Many, last.Next, last.Last));
            Assert.Equal(1L, last.Declined);
            return 0;
        });
    }

    [Fact]
    public void TheLastCandidate_LeavesNoChoicePoint()
    {
        // The last clause of its group is not the last of the predicate.
        Assert.True(Holds("call_det(g(7, 100), D), D == true."));
        // Another candidate follows the fiftieth.
        Assert.True(Holds("call_det(g(7, 50), D), D == false."));
        // With the rest of its group retracted and still in the chain, the
        // one clause left is the one candidate the call can see.
        Assert.True(Holds("forall(between(1, 99, J), retract(g(5, J))), call_det(g(5, 100), D), D == true."));
        // Guards the first: with the iteration off the chain leaves its
        // choice point behind that clause.
        Assert.True(WithCandidates(false, () => Holds("call_det(g(7, 100), D), D == false.")));
    }

    [Fact]
    public void TheAnswers_AreTheChainsInItsOrder()
    {
        Assert.True(Holds("findall(J, g(7, J), L), numlist(1, 100, L)."));
        Assert.True(Holds("findall(J, (g(7, J), J > 97), L), L == [98, 99, 100]."));
        Assert.True(Holds("findall(A-B, (g(1, A), A < 3, g(2, B), B < 3), L), L == [1-1, 1-2, 2-1, 2-2]."));
        Assert.True(Holds("once(g(9, J)), J == 1."));
        // Clauses that match anything take their place among the keyed ones.
        Assert.True(Holds("findall(X, m(1, X), L), L == [w0, z, a, w1, b, w2, d]."));
        Assert.True(Holds("findall(X, m(2, X), L), L == [w0, w1, c, w2]."));
        Assert.True(Holds("findall(X, m(3, X), L), L == [w0, w1, w2]."));
    }

    [Fact]
    public void ACallSeesTheDatabaseAsItWasWhenItBegan()
    {
        // A clause of the group retracted while the call is among its
        // solutions is still one of them; the next call has it no more.
        Assert.True(Holds(
            "findall(J, (g(3, J), ( J =:= 1 -> retract(g(3, 2)), retract(g(3, 100)) ; true )), L), "
            + "numlist(1, 100, L), findall(J, g(3, J), L2), length(L2, 98), \\+ memberchk(2, L2)."));
        // One added while the call is among its solutions is not one of them.
        Assert.True(Holds(
            "findall(J, (g(4, J), ( J =:= 1 -> assertz(g(4, 999)), asserta(g(4, 0)) ; true )), L), "
            + "numlist(1, 100, L), findall(J, g(4, J), [0|L2]), last(L2, 999)."));
        // Every solution retracts the clause after it: all are still seen.
        Assert.True(Holds(
            "findall(J, (g(6, J), K is J + 1, ( retract(g(6, K)) -> true ; true )), L), "
            + "numlist(1, 100, L), findall(J, g(6, J), L2), L2 == [1]."));
        // The sweep unlinks what was retracted; the calls after it agree.
        Assert.True(Holds(
            "forall(between(1, 50, J), retract(g(8, J))), garbage_collect_clauses, "
            + "findall(J, g(8, J), L), numlist(51, 100, L), call_det(g(8, 100), D), D == true."));
    }

    // A head of the chain that died, with another head put in front of it by
    // an asserta, is still in the chain until the sweep. A choice point
    // resting on it was not seen by the sweep, which then ran in the middle
    // of the call and took out of the chain the clauses the call retracted
    // and had yet to reach: four solutions lost. The same with the iteration
    // and without it, and with the first argument free.
    [Theory]
    [InlineData(true, "t(b, V)", "[36,36,36,36,36,15,15,15,22,22,22,40]")]
    [InlineData(false, "t(b, V)", "[36,36,36,36,36,15,15,15,22,22,22,40]")]
    [InlineData(true, "t(_, V)", "[36,36,36,36,36,23,23,23,23,23,23,11,15,15,15,22,22,22,30,35,35,35,35,35,40]")]
    [InlineData(false, "t(_, V)", "[36,36,36,36,36,23,23,23,23,23,23,11,15,15,15,22,22,22,30,35,35,35,35,35,40]")]
    public void ASweepDoesNotRunUnderACallRestingOnADeadHead(bool candidates, string call, string expected)
    {
        string program = """
            :- dynamic(t/2).
            run(L) :-
              assertz(t("s", 6)), assertz(t(_, 8)), assertz(t(_, 9)), assertz(t([k], 11)),
              findall(V, ( t([k], V), assertz(t(b, 15)), asserta(t("s", 16)) ), _),
              findall(V, ( t("s", V), assertz(t(_, 22)), asserta(t(a, 23)) ), _),
              findall(V, ( t([k], V), ( retract(t("s", _)) -> true ; true ) ), _),
              assertz(t([k], 30)),
              findall(V, ( t([k], V), assertz(t(h(_, _), 35)), asserta(t(b, 36)) ), _),
              assertz(t(_, 40)),
              findall(V, ( CALL, ( retract(t(f(y), _)) -> true ; true ) ), L).
            """.Replace("CALL", call);
        string answer = WithCandidates(candidates, () =>
        {
            var e = Engine(program);
            var r = e.Query("run(L), atomic_list_concat(L, ',', A).");
            Assert.True(r.Success);
            return $"[{r.Bindings["A"]}]";
        });
        Assert.Equal(expected, answer);
    }

    // The cases of AgainstTheChainRunFromItsHead_EveryAnswerIsTheSame that take seconds each.
    [Theory]
    [Trait("Category", "Slow")]
    [Trait("Area", "dynamic")]
    [InlineData(11)]
    [InlineData(77003)]
    [InlineData(90210)]
    public void AgainstTheChainRunFromItsHead_EveryAnswerIsTheSame_Slow(int seed)
        => AgainstTheChainRunFromItsHead_EveryAnswerIsTheSame(seed);

    // One query of assertz, asserta, retract, calls and calls that change the
    // predicate from among their own solutions, with keys of every kind and
    // clauses that match anything: with the iteration and without it the
    // answers are the same. Not whether a call left a choice point, which
    // the iteration settles by design where the chain could not.
    [Theory]
    [InlineData(2026)]
    [InlineData(5)]
    public void AgainstTheChainRunFromItsHead_EveryAnswerIsTheSame(int seed)
    {
        string program = RandomProgram(seed);
        string Run(bool candidates) => WithCandidates(candidates, () =>
        {
            var output = new StringWriter();
            var e = new PrologEngine { Out = output };
            e.IlPromotion.Threshold = 0;
            e.ConsultString(program);
            Assert.True(e.Query("run.").Success);
            return output.ToString();
        });
        string with = Run(true), without = Run(false);
        o.WriteLine($"{with.Length} characters of answers");
        // ANTI-VACUITY: the run did answer calls.
        Assert.True(with.Length > 2000, "the program wrote too little to compare");
        Assert.Equal(without, with);
    }

    private static string RandomProgram(int seed)
    {
        var rng = new Random(seed);
        string[] keys = { "a", "b", "c", "1", "2", "f(_)", "f(x)", "h(_, _)", "[k]", "[]", "\"s\"", "_", "_" };
        string[] calls = { "a", "b", "c", "d", "1", "2", "3", "f(x)", "f(y)", "h(1, 2)", "[k]", "[]", "\"s\"", "1.5", "_" };
        var sb = new StringBuilder(":- dynamic(t/2).\nw(X) :- write(X), nl.\n");
        sb.Append("run :- true");
        int value = 0;
        for (int op = 0; op < 500; op++)
        {
            string k = keys[rng.Next(keys.Length)], c = calls[rng.Next(calls.Length)], c2 = calls[rng.Next(calls.Length)];
            switch (rng.Next(12))
            {
                case 0: case 1: case 2: case 3:
                    sb.Append($",\n  assertz(t({k}, {++value}))");
                    break;
                case 4:
                    sb.Append($",\n  asserta(t({k}, {++value}))");
                    break;
                case 5:
                    sb.Append($",\n  ( retract(t({c}, _)) -> true ; true )");
                    break;
                case 6: case 7:
                    sb.Append($",\n  findall(V, t({c}, V), L{op}), w(q({op}, L{op}))");
                    break;
                case 8:
                    // Retracts from among its own solutions.
                    sb.Append($",\n  findall(V, ( t({c}, V), ( retract(t({c2}, _)) -> true ; true ) ), L{op}), w(r({op}, L{op}))");
                    break;
                case 9:
                    // Adds from among its own solutions. Not with the first
                    // argument free: every clause would add two, and a few
                    // such calls make the table too large to run.
                    if (c == "_") c = "b";
                    sb.Append($",\n  findall(V, ( t({c}, V), assertz(t({k}, {++value})), asserta(t({c2}, {++value})) ), L{op}), w(s({op}, L{op}))");
                    break;
                case 10:
                    sb.Append($",\n  ( t({c}, V{op}) -> w(first({op}, V{op})) ; w(none({op})) )");
                    break;
                default:
                    if (rng.Next(3) == 0) sb.Append(",\n  garbage_collect_clauses");
                    break;
            }
        }
        sb.Append(",\n  findall(V, t(_, V), All), w(All).\n");
        return sb.ToString();
    }
}
