using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Shumway.Builtins;
using Shumway.Core;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-077: the tables are the engine's, and several queries of one
/// engine use them. A query left with solutions to give has no evaluation
/// open, so another one evaluates and changes what it likes; a query a
/// builtin starts inside an evaluation may not read a table that evaluation
/// has not finished.</summary>
public sealed class TablingAcrossQueriesTests
{
    private const string Program = @"
        :- dynamic edge/2.
        :- table path/2, sq/1.
        edge(a, b). edge(b, c).
        path(X, Y) :- path(X, Z), edge(Z, Y).
        path(X, Y) :- edge(X, Y).
        sq(X) :- sq(Y), X is Y + 1, X < 4.
        sq(1).
        ";

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AQueryLeftWithSolutionsToGive_DoesNotHinderAnother(int threshold)
    {
        var engine = new PrologEngine { Error = TextWriter.Null };
        engine.IlPromotion.BackgroundCompilation = false;
        engine.IlPromotion.Threshold = threshold;
        engine.ConsultString(Program);

        using var left = engine.QueryAll("path(a, Y).").GetEnumerator();
        Assert.True(left.MoveNext());
        var given = new List<string> { left.Current.Bindings["Y"].ToString()! };

        // Another query evaluates a table of its own, reads the first one's,
        // and changes what that one was computed from.
        Assert.True(engine.Query("findall(X, sq(X), L), L == [1,2,3].").Success);
        Assert.True(engine.Query("findall(Y, path(a, Y), L), msort(L, S), S == [b,c].").Success);
        Assert.True(engine.Query("assertz(edge(c, d)).").Success);
        Assert.True(engine.Query("findall(Y, path(a, Y), L), msort(L, S), S == [b,c,d].").Success);

        // The one left goes on over the answers its table had.
        while (left.MoveNext()) given.Add(left.Current.Bindings["Y"].ToString()!);
        given.Sort();
        Assert.Equal(new[] { "b", "c" }, given);
        Assert.True(engine.Query("findall(Y, path(a, Y), L), msort(L, S), S == [b,c,d].").Success);
    }

    private static int _registered;

    // '$tq_nested'(+GoalText, -Result): runs the goal as a query of the
    // engine while the query that called it waits, as a foreign predicate may.
    private static void RegisterNested()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 1) return;
        BuiltinsRegistry.Register("$tq_nested", 2, a =>
        {
            var host = (PrologEngine)a.Host!;
            string goal = AtomTable.GetById(RegisterMarshalling.DerefRegisterCell(a, 0).AsAtomId)!.Name;
            var solution = host.Query(
                $"catch(({goal} -> R = yes ; R = no), error(permission_error(A, T, N/_), _), atom_concat(A, T, AT)), "
                + "( var(R) -> atom_concat(AT, N, R) ; true ).");
            string result = solution.Success ? solution.Bindings["R"].ToString()! : "failed";
            return a.UnifyRegisterWithCell(1, Cell.Atom(AtomTable.Intern(result, permanent: true).Id));
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AQueryStartedInsideAnEvaluation_ReadsOtherTables_AndIsRefusedTheOneBeingEvaluated(int threshold)
    {
        RegisterNested();
        var engine = new PrologEngine { Error = TextWriter.Null };
        engine.IlPromotion.BackgroundCompilation = false;
        engine.IlPromotion.Threshold = threshold;
        engine.ConsultString(Program + @"
            :- table outer/1.
            outer(r(Done, New, Own)) :-
                sq(_),
                '$tq_nested'('findall(X, sq(X), [1,2,3])', Done),
                '$tq_nested'('findall(Y, path(a, Y), [_,_])', New),
                '$tq_nested'('outer(_)', Own).
            ");
        for (int round = 0; round < 2; round++)
        {
            var solutions = engine.QueryAll("outer(R).").ToList();
            Assert.Single(solutions);
            Assert.Equal("r(yes, yes, accessincomplete_tableouter)", solutions[0].Bindings["R"].ToString());
        }
    }
}
