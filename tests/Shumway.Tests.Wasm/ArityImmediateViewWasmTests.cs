using System.IO;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>ADR-015, amendment of 2026-12-07, on the wasm tier as on the others:
/// under <c>arity_compat</c> a call in the module of a dynamic predicate's
/// snapshot (ADR-054) goes on in the chain when the predicate changes, so it
/// sees a clause added at the end and not one removed. Without the mode it
/// keeps the clauses it began with.</summary>
public sealed class ArityImmediateViewWasmTests
{
    private const string Corpus = """
        :- dynamic(s/1).
        s(1). s(2).
        grow :- s(X), write(X), write(' '), X < 4, Y is X + 2, assertz(s(Y)), fail.
        grow.
        :- dynamic(d/1).
        d(1). d(2). d(3).
        removed :- d(X), write(X), write(' '), X == 1, retract(d(2)), fail.
        removed.
        :- dynamic(ix/2).
        ix(1, a). ix(2, a). ix(3, a). ix(4, a). ix(5, a). ix(6, a). ix(7, a). ix(5, b). ix(8, a). ix(9, a).
        keyed :- ix(5, Y), write(Y), write(' '), Y == a, assertz(ix(5, c)), fail.
        keyed.
        :- dynamic(o/2).
        o(1, a). o(1, b).
        other :- o(X, a), write(X), write(' '), X < 3, Y is X + 1, assertz(o(Y, a)), fail.
        other.
        warm :- ( s(_), fail ; true ), ( d(_), fail ; true ), ( ix(3, _), fail ; true ), ( o(_, a), fail ; true ).
        """;

    private static int Fid(string name, int arity)
        => FunctorTable.Intern(AtomTable.Intern(name, permanent: true).Id, arity);

    private static string Printed(string goal, bool arity, string held)
    {
        var (e, _, _) = TieredEngine.BuildWithWorld(Corpus, wasmThreshold: 1);
        var output = new StringWriter();
        e.Out = output;
        // The module of a snapshot is the subject: with the fact tables on, a
        // predicate of facts a module reads has none (ADR-054).
        e.FactTables = false;
        if (arity) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        Assert.True(e.Query("warm.").Success);
        var (name, ar) = held is "ix" or "o" ? (held, 2) : (held, 1);
        Assert.True(e.IlPromotion.Wasm!.HasShadow(Fid(name, ar)), $"{held} runs no module of its snapshot");
        output.GetStringBuilder().Clear();
        Assert.True(e.Query(goal + ".").Success, goal);
        return output.ToString();
    }

    private const string Table = """
        :- dynamic(t/2).
        fill(0) :- !.
        fill(N) :- K is N mod 50, assertz(t(N, K)), N1 is N - 1, fill(N1).
        look(0, S, S) :- !.
        look(N, S0, S) :- t(N, K), S1 is S0 + K, N1 is N - 1, look(N1, S1, S).
        seen(N) :- t(N, X), write(X), write(' '), X == 1, assertz(t(N, 2)), fail.
        seen(_).
        two(N) :- assertz(t(N, 1)), assertz(t(N, 5)).
        """;

    // With the fact tables on, no module reads one under arity_compat:
    // until the predicate has a snapshot its calls leave for the host,
    // whose table answers them and follows the view. Without the flag the
    // module reads the table itself, and the call keeps the two rows it
    // began with.
    [Theory]
    [InlineData(false, "1 5 ")]
    [InlineData(true, "1 5 2 ")]
    public void ACallFromAModule_OverAFactTable_SeesEachClauseAsItIs(bool mode, string printed)
    {
        var (e, _) = TieredEngine.Build(Table);
        var output = new StringWriter();
        e.Out = output;
        if (mode) Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        // The host answers until it has built the table, and seen/1 runs
        // before so that its module is the caller.
        Assert.True(e.Query("fill(1000), look(1000, 0, S), S =:= 24500.").Success);
        for (int n = 2000; n < 2003; n++) Assert.True(e.Query($"two({n}), seen({n}).").Success);
        Assert.True(e.Query("two(3000).").Success);

        long answered = e.FactCallsAnswered, inModule = e.FactCallsInModule;
        output.GetStringBuilder().Clear();
        Assert.True(e.Query("seen(3000).").Success);
        Assert.Equal(printed, output.ToString());
        Assert.True(e.Query("look(1000, 0, S), S =:= 24500.").Success);
        // ANTI-VACUITY: the table answered each call, and those of look/3
        // inside its module only without the flag.
        Assert.Equal((mode ? 0 : 1000, 1001),
            ((int)(e.FactCallsInModule - inModule), (int)(e.FactCallsAnswered - answered)));
    }

    [Theory]
    [InlineData("grow", "s", "1 2 3 4 5 ", "1 2 ")]
    [InlineData("removed", "d", "1 3 ", "1 2 3 ")]
    [InlineData("keyed", "ix", "a b c ", "a b ")]
    // Bound in its second argument alone: the module's snapshot leaves the
    // choice point the first argument leaves.
    [InlineData("other", "o", "1 2 ", "1 ")]
    public void ACallInTheModule_SeesEachClauseAsItIs(string goal, string held, string arity, string standard)
    {
        Assert.Equal(arity, Printed(goal, arity: true, held));
        Assert.Equal(standard, Printed(goal, arity: false, held));
    }
}
