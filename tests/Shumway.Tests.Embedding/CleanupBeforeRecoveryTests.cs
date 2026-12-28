using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// An exception that leaves a scope of setup_call_cleanup/3 whose goal exited
/// with a choice point runs its cleanup before the recovery goal of the catch/3
/// that takes it, as a cut runs it before the goal after the cut.
/// </summary>
public sealed class CleanupBeforeRecoveryTests
{
    private const string Corpus = @"
        :- dynamic(seen/1).
        note(X) :- assertz(seen(X)).
        n(1). n(2). n(3).
        foo(_).
        open_scope(C) :- setup_call_cleanup(true, n(_), note(C)).
        t1 :- catch((open_scope(c), throw(x)), x, note(handler)), note(after), foo(1), note(end).
        nested :- catch((open_scope(outer), open_scope(inner), throw(x)), x, note(handler)).
        reraised :- catch(catch((open_scope(c), throw(x)), y, note(no)), x, note(handler)).
        in_two :- catch((open_scope(a), catch((open_scope(b), throw(x)), x, note(first)), throw(y)), y, note(second)).
        bad :- catch((setup_call_cleanup(true, n(_), throw(from_cleanup)), throw(x)), E, note(E)).
        failing :- catch((setup_call_cleanup(true, n(_), fail), throw(x)), E, note(E)).
        ran(E) :- catch((open_scope(c), E = 1, atom_length(_, _)), error(K, _), note(K)).
        % The recovery goal's arguments, across a collection in the cleanup.
        list(0, []) :- !.
        list(N, [N|T]) :- N1 is N - 1, list(N1, T).
        big :- list(3000, _), garbage_collect, list(300, _).
        kept :- list(20, L), length(L0, 400), catch(( foo(L0), setup_call_cleanup(true, n(_), big), throw(x)), x, sum(L, 0)).
        sum([], S) :- note(sum(S)).
        sum([X|Xs], S) :- S1 is S + X, sum(Xs, S1).
        % The scope ended inside another cleanup, and in a goal of forall/2.
        within :- catch(setup_call_cleanup(true, throw(z), (catch((open_scope(c), throw(x)), x, note(h)), note(cleanup))), z, note(end)).
        each :- forall(n(X), catch((open_scope(X), throw(x)), x, note(h(X)))).
        got(G, R) :- retractall(seen(_)), G, findall(X, seen(X), R).
        ";

    private static readonly (string Goal, string Seen)[] Goals =
    {
        ("t1", "[c,handler,after,end]"),
        ("nested", "[inner,outer,handler]"),
        ("reraised", "[c,handler]"),
        ("in_two", "[b,first,a,second]"),
        ("bad", "[x]"),
        ("failing", "[x]"),
        ("ran(_)", "[c,instantiation_error]"),
        ("kept", "[sum(210)]"),
        ("within", "[c,h,cleanup,end]"),
        ("each", "[1,h(1),2,h(2),3,h(3)]"),
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheCleanupRunsFirst(bool compiled)
    {
        var engine = new PrologEngine();
        engine.IlPromotion.Threshold = compiled ? 1 : 0;
        engine.IlPromotion.BackgroundCompilation = false;
        engine.ConsultString(Corpus);
        for (int round = 0; round < 3; round++)
            foreach (var (goal, seen) in Goals)
                Assert.Equal((goal, seen), (goal, Answer(engine, goal)));
    }

    private static string Answer(PrologEngine engine, string goal)
    {
        var answer = engine.Query("got(" + goal + ", R), with_output_to(atom(A), writeq(R)).");
        Assert.True(answer.Success, goal);
        return answer.Bindings["A"].ToString()!.Trim('\'');
    }
}
