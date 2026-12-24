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
        warm :- ( s(_), fail ; true ), ( d(_), fail ; true ), ( ix(3, _), fail ; true ).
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
        var (name, ar) = held == "ix" ? ("ix", 2) : (held, 1);
        Assert.True(e.IlPromotion.Wasm!.HasShadow(Fid(name, ar)), $"{held} runs no module of its snapshot");
        output.GetStringBuilder().Clear();
        Assert.True(e.Query(goal + ".").Success, goal);
        return output.ToString();
    }

    [Theory]
    [InlineData("grow", "s", "1 2 3 4 5 ", "1 2 ")]
    [InlineData("removed", "d", "1 3 ", "1 2 3 ")]
    [InlineData("keyed", "ix", "a b c ", "a b ")]
    public void ACallInTheModule_SeesEachClauseAsItIs(string goal, string held, string arity, string standard)
    {
        Assert.Equal(arity, Printed(goal, arity: true, held));
        Assert.Equal(standard, Printed(goal, arity: false, held));
    }
}
