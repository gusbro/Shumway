using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-054, fact tables amendment: a module answers a call of a
/// dynamic predicate with no snapshot from the host's table of its facts,
/// when the table is of atoms and integers and one row may match the call.
/// Every answer is checked against Tier-0, and the calls the modules took
/// are counted.</summary>
public sealed class FactTableModuleTests
{
    // t/3 holds a thousand facts, past what a snapshot takes, so a call of
    // it from a module finds no module to enter. Its rows are t(N, N mod 50,
    // v), the largest N first.
    private const string Corpus = """
        :- use_module(library(lists)).
        :- use_module(library(coroutining)).
        :- dynamic(t/3).
        fill(0) :- !.
        fill(N) :- K is N mod 50, assertz(t(N, K, v)), N1 is N - 1, fill(N1).
        look(0, S, S) :- !.
        look(N, S0, S) :- t(N, K, v), S1 is S0 + K, N1 is N - 1, look(N1, S1, S).
        in_last(N, K) :- t(N, K, _).
        mid(N, K, V) :- t(N, K, V0), V = V0.
        by_second(K, L) :- findall(N, t(N, K, _), L).
        first_of(K, N) :- t(N, K, _), !.
        twice(N, X) :- t(N, X, X).
        undone(N, K) :- ( t(N, K, _), K == none ; true ).
        frozen(N, K, W) :- freeze(K, W = woken), t(N, K, _).
        through(K) :- length(L, 1), L = [N], N = 57, t(N, K, _).
        added(N) :- assertz(t(N, 1, v)), t(N, K, _), K == 1.
        trailed(0, [], []) :- !.
        trailed(N, [K|Ks], [V|Vs]) :- t(N, K, V), N1 is N - 1, trailed(N1, Ks, Vs).
        all_bound([]).
        all_bound([X|T]) :- nonvar(X), all_bound(T).
        all_free([]).
        all_free([X|T]) :- var(X), all_free(T).
        fills_the_trail(N) :- length(Ks, N), length(Vs, N),
            ( \+ ( trailed(N, Ks, Vs), all_bound(Ks), all_bound(Vs) ) -> fail ; all_free(Ks), all_free(Vs) ).
        :- dynamic(u/2).
        fill_u(0) :- !.
        fill_u(N) :- assertz(u(N, f(N))), N1 is N - 1, fill_u(N1).
        look_u(0) :- !.
        look_u(N) :- u(N, f(M)), M == N, N1 is N - 1, look_u(N1).
        :- dynamic(m/2).
        :- mode m(+, -) is det.
        fill_m(0) :- !.
        fill_m(N) :- assertz(m(N, N)), N1 is N - 1, fill_m(N1).
        look_m(0) :- !.
        look_m(N) :- m(N, K), K == N, N1 is N - 1, look_m(N1).
        """;

    private static (PrologEngine Plain, PrologEngine Tiered) Both()
    {
        var plain = new PrologEngine();
        plain.IlPromotion.Threshold = 0;
        plain.ConsultString(Corpus);
        var (tiered, _) = TieredEngine.Build(Corpus);
        // The host answers until it has built the table: look/3 calls past that.
        const string fill = "fill(1000), look(1000, 0, S), S =:= 24500.";
        Assert.True(plain.Query(fill).Success, "Tier-0");
        Assert.True(tiered.Query(fill).Success, "the tier");
        return (plain, tiered);
    }

    // Twice: the host builds the hash a call keys by at the first, and the
    // modules take the calls of the second.
    private static void TakenInModule(PrologEngine plain, PrologEngine tiered, string goal, int calls)
    {
        Assert.True(plain.Query(goal).Success, goal + " on Tier-0");
        Assert.True(tiered.Query(goal).Success, goal + " on the tier");
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query(goal).Success, goal + " on the tier, again");
        Assert.Equal(calls, tiered.FactCallsInModule - before);
        Assert.False(tiered.IlPromotion.Wasm!.HasShadow(Fid("t", 3)), "t/3 ran as a snapshot: the table was not asked");
    }

    [Fact]
    public void ACallOfATableFilledInItsQuery_IsAnsweredInsideTheModule()
    {
        var (_, tiered) = Both();
        // Of the thousand calls of look/3, the ones after the host built the table and its hash.
        Assert.True(tiered.FactCallsInModule >= 400,
            $"{tiered.FactCallsInModule} calls answered inside the modules, {tiered.FactCallsAnswered} in all, of 1000");
    }

    [Theory]
    // A call in the last place of its clause, and one with a goal after it.
    [InlineData("in_last(57, K), K == 7.", 1)]
    [InlineData("mid(57, K, V), K == 7, V == v.", 1)]
    [InlineData(@"\+ in_last(57, 8), \+ in_last(4000, _), \+ mid(57, _, w).", 3)]
    // A binding the call made is undone with it.
    [InlineData("undone(57, K), var(K).", 1)]
    // An argument bound through a variable is the term it is bound to.
    [InlineData("through(K), K == 7.", 1)]
    // What is no atom and no integer matches no row.
    [InlineData(@"\+ in_last(1.5, _), \+ in_last(f(x), _), \+ in_last(57, ""7""), \+ in_last(100000000000000000000000, _).", 4)]
    public void TheModulesAnswers_AreTierZeros(string goal, int inModule)
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, goal, inModule);
    }

    // One variable in two arguments: the second is bound by the first.
    [Fact]
    public void AVariableInTwoArguments_IsOneTerm()
    {
        var (plain, tiered) = Both();
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(t(3000, same, same)), assertz(t(3001, same, other)).").Success);
        TakenInModule(plain, tiered, @"twice(3000, X), X == same, \+ twice(3001, _), \+ twice(57, _).", 3);
    }

    // Two rows the call may match: its choice point and the rows after the
    // first are the host's, and so is the call.
    [Theory]
    [InlineData("by_second(7, L), length(L, 20), sum_list(L, 9640), L = [957, 907|_].")]
    [InlineData("first_of(7, N), N == 957.")]
    [InlineData("in_last(N, K), N == 1000, K == 0.")]
    public void ACallSeveralRowsMayMatch_IsTheHosts(string goal)
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, goal, 0);
    }

    // An attributed variable among the arguments: its binding wakes a goal, which is the host's.
    [Fact]
    public void ACallWithAnAttributedVariable_IsTheHosts()
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, "frozen(57, K, W), K == 7, W == woken.", 0);
    }

    // A row retracted is no row of the calls after it: the one row left
    // under its key is the call's, where there were two.
    [Fact]
    public void ARetractedRow_IsNotAnsweredInsideTheModule()
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, "in_last(57, 7).", 1);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("retract(t(57, 7, v)).").Success);
        TakenInModule(plain, tiered, @"\+ in_last(57, _).", 1);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("assertz(t(2000, 7, w)), retract(t(2000, 7, w)), assertz(t(2000, 8, x)).").Success);
        TakenInModule(plain, tiered, @"\+ in_last(2000, 7), in_last(2000, K), K == 8.", 2);
    }

    // A row added is a row of the calls after it, in a table that grows too.
    [Fact]
    public void ARowAdded_IsAnsweredInsideTheModule()
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, "in_last(57, 7).", 1);
        Assert.True(plain.Query("added(5001), added(5002).").Success);
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query("added(5001), added(5002).").Success, "a row added was not found");
        // Each counted once, with the module left and entered again between them.
        Assert.Equal(2, tiered.FactCallsInModule - before);
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("fill(400), look(1000, 0, S), S =:= 24500, in_last(5002, 1).").Success);
    }

    // A fact with a structure waits for a heap to be laid on: the table is
    // not the module's until it has its place, nor after.
    [Fact]
    public void ARowWaitingForItsPlace_IsTheHosts()
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, "in_last(57, 7).", 1);
        foreach (var engine in new[] { plain, tiered })
        {
            engine.ConsultString("t(6001, g(y), v).");
            Assert.True(engine.Query("in_last(6001, K), K == g(y), in_last(57, 7).").Success, "a fact read after the table was built");
            Assert.True(engine.Query("assertz(t(6000, f(x), v)), in_last(6000, K), K == f(x), in_last(57, 7).").Success);
        }
    }

    [Fact]
    public void ATableWithStructures_IsTheHosts()
    {
        var (plain, tiered) = Both();
        long before = tiered.FactCallsInModule;
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("fill_u(1000), look_u(1000), look_u(1000).").Success);
        Assert.Equal(before, tiered.FactCallsInModule);
    }

    [Fact]
    public void APredicateWithDeterministicModes_IsTheHosts()
    {
        var (plain, tiered) = Both();
        long before = tiered.FactCallsInModule;
        foreach (var engine in new[] { plain, tiered })
            Assert.True(engine.Query("fill_m(1000), look_m(1000), look_m(1000).").Success);
        Assert.Equal(before, tiered.FactCallsInModule);
    }

    [Fact]
    public void ATableEmptied_AnswersNoCall()
    {
        var (plain, tiered) = Both();
        TakenInModule(plain, tiered, "in_last(57, 7).", 1);
        foreach (var engine in new[] { plain, tiered })
        {
            Assert.True(engine.Query(@"retractall(t(_, _, _)), \+ in_last(57, _), \+ in_last(_, 7).").Success, "after retractall/1");
            Assert.True(engine.Query(@"fill(100), look(100, 0, _), in_last(57, 7), \+ in_last(500, _).").Success, "filled again");
        }
    }

    // Two bindings a call, each of a variable older than the one choice
    // point under them all, and no frame left on the stack: the trail fills
    // alone, and the module leaves for the host to grow it. Undone
    // afterwards, down to the first.
    [Fact]
    public void CallsThatFillTheTrail_LeaveForTheHost()
    {
        var (plain, tiered) = Both();
        Assert.True(plain.Query("fills_the_trail(1000).").Success, "Tier-0");
        long before = tiered.FactCallsInModule;
        Assert.True(tiered.Query("fills_the_trail(1000).").Success, "the tier");
        long inModule = tiered.FactCallsInModule - before;
        Assert.True(inModule >= 900, $"{inModule} calls answered inside the modules, of 1000");
    }

    private static int Fid(string name, int arity)
        => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);
}
