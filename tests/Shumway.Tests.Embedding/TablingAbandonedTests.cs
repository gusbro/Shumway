using System;
using System.IO;
using System.Threading;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A tabled call left by an error, a time limit or a cancelled query
/// leaves no table with a part of its answers behind.</summary>
public class TablingAbandonedTests
{
    private const string Program = @"
:- table path/2, bad/1, slow/1, deep/1, outer/1, inner/1, both/1, long/1, limited/1.
edge(a,b). edge(b,c). edge(c,a). edge(c,d).
path(X,Y) :- path(X,Z), edge(Z,Y).
path(X,Y) :- edge(X,Y).
bad(X) :- bad(Y), X is Y + foo.
bad(1).
slow(X) :- slow(Y), X is Y+1, X < 100000000.
slow(0).
deep(X) :- member(X, [1,2]), _ is foo + X.
inner(X) :- member(X, [1,2]), Y is foo + X, Y > 0.
outer(X) :- catch(inner(X), _, X = err).
outer(0).
both(X) :- catch(inner(X), _, X = err).
both(X) :- inner(X).
long(X) :- between(1, 1000000000, X), X < 0.
limited(R) :- time_out(long(_), 200, R).
four(F) :- findall(Y, path(F,Y), L0), sort(L0, [a,b,c,d]).
";

    private static PrologEngine Engine()
    {
        var e = new PrologEngine();
        e.ConsultString(Program);
        return e;
    }

    private static void Holds(PrologEngine e, string goal) => Assert.True(e.Query(goal).Success, goal);

    [Fact]
    public void AfterAnError_EveryTableIsWhole()
    {
        var e = Engine();
        for (int i = 0; i < 3; i++)
        {
            Holds(e, "catch(bad(_), error(type_error(_,_),_), true).");
            Holds(e, "four(a).");
            Holds(e, "catch(bad(_), error(type_error(_,_),_), true), four(b).");
        }
    }

    [Fact]
    public void AnErrorNobodyCatches_LeavesNoTable()
    {
        var e = Engine();
        Assert.ThrowsAny<ShumwayPrologException>(() => e.Query("bad(_)."));
        Holds(e, "four(a).");
        Assert.ThrowsAny<ShumwayPrologException>(() => e.Query("bad(_)."));
    }

    [Fact]
    public void AfterATimeLimit_EveryTableIsWhole()
    {
        var e = Engine();
        Holds(e, "time_out(slow(_), 300, R), R == time_out.");
        Holds(e, "four(a).");
        Holds(e, "time_out(slow(_), 300, R), R == time_out, four(c).");
    }

    [Fact]
    public void AfterACancelledQuery_EveryTableIsWhole()
    {
        var e = Engine();
        using var cancel = new CancellationTokenSource(300);
        Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            foreach (var _ in e.QueryAll("slow(_).", cancel.Token)) { }
        });
        Holds(e, "four(a).");
        Holds(e, "four(b).");
    }

    // The error leaves the inner call and not the fixpoint it is part of.
    [Fact]
    public void AnErrorCaughtInsideAnotherTable_IsRaisedAgain()
    {
        var e = Engine();
        Holds(e, "findall(X, outer(X), L0), msort(L0, L), L == [0,err].");
        for (int i = 0; i < 2; i++)
            Holds(e, "catch((inner(_), fail), error(type_error(_,_),_), true).");
        Holds(e, "four(a).");
        // Also when both are in one fixpoint, or a time limit leaves it.
        e = Engine();
        Holds(e, "catch((both(_), fail), error(type_error(_,_),_), true).");
        Holds(e, "limited(R), R == time_out.");
        Holds(e, "four(d2) -> fail ; four(a).");
    }

    // The table that catches the error of an inner one is whole; the inner one
    // is not.
    [Fact]
    public void AnInnerErrorThatWasCaught_LeavesTheOuterTableItsOwnState()
    {
        var e = new PrologEngine();
        e.ConsultString(@"
:- table in/1, good/1, bad/1.
in(X) :- member(X, [1,2]), _ is foo + X.
good(X) :- catch(in(X), error(type_error(_,_),_), X = err).
bad(X) :- catch(in(X), error(type_error(_,_),_), true), _ is foo + 1.
");
        for (int i = 0; i < 2; i++)
        {
            Holds(e, "findall(X, good(X), [err]).");
            Holds(e, "catch((in(_), fail), error(type_error(_,_),_), true).");
            Holds(e, "findall(X, good(X), [err]), catch((in(_), fail), error(type_error(_,_),_), true).");
            Holds(e, "catch((bad(_), fail), error(type_error(_,_),_), true).");
        }
    }

    [Fact]
    public void TabledNegation_RecoversToo()
    {
        var e = new PrologEngine();
        e.ConsultString(@"
:- table win/1, broken/1.
move(a,b). move(b,a). move(b,e). move(c,d).
win(X) :- move(X,Y), \+ win(Y).
broken(X) :- member(X, [1,2]), \+ broken(X), _ is foo + X.
right :- findall(X, win(X), L0), sort(L0, [b,c]), well_founded(win(a), false), well_founded(win(c), true).
");
        Holds(e, "right.");
        Holds(e, "catch(broken(_), error(type_error(_,_),_), true).");
        Holds(e, "right.");
        Holds(e, "catch(well_founded(broken(1), _), error(type_error(_,_),_), true).");
        Holds(e, "right.");
    }
}
