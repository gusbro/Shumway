using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// A last goal with no arguments compiles to <c>deallocate; execute</c>, with
/// nothing between them and the call before. When that call is of a goal held
/// in a variable, the deallocate after it is not the end of the clause: the
/// goal returns to the clause and the last one runs.
/// </summary>
public sealed class LastGoalAfterAMetaCallTests
{
    private const string Corpus = @"
        :- dynamic(note/1).
        ok.
        m(1). m(2).
        say :- assertz(note(said)).
        no :- fail.
        last_call(G) :- G, say.
        last_fails(G) :- G, no.
        last_undefined(G) :- G, there_is_no_such_goal.
        last_findall(G) :- G, findall(x, say, _).
        last_catch(G) :- G, catch(say, _, true).
        last_ite(G) :- G, ( m(3) -> true ; say ).
        last_disjunction(G) :- G, ( say ; no ).
        last_qualified(G) :- G, user:say.
        last_called(G) :- G, call(say).
        after_a_goal(G) :- ( m(_), G ), say.
        after_a_conjunction :- call(( m(X), X > 1 )), say.
        after_an_if :- call(( m(1) -> m(2) )), say.
        after_a_negation :- call(\+ fail), say.
        said(G, N) :- retractall(note(_)), findall(x, G, L), length(L, S),
            findall(x, note(said), M), length(M, C), N = S-C.
        down(0) :- !.
        down(N) :- N1 is N - 1, m(1), G = down(N1), G.
        ";

    private static readonly string[] Goals =
    {
        @"said(last_call(ok), N), N == 1-1.",
        @"said(last_call((ok, ok)), N), N == 1-1.",
        @"said(last_call(m(_)), N), N == 2-2.",
        @"\+ last_fails(ok).",
        @"catch(last_undefined(ok), error(E, _), true), E == existence_error(procedure, there_is_no_such_goal/0).",
        @"said(last_findall(ok), N), N == 1-1.",
        @"said(last_catch(ok), N), N == 1-1.",
        @"said(last_ite(ok), N), N == 1-1.",
        @"said(last_disjunction(ok), N), N == 1-1.",
        @"said(last_qualified(ok), N), N == 1-1.",
        @"said(last_called(ok), N), N == 1-1.",
        @"said(after_a_goal(ok), N), N == 2-2.",
        @"said(after_a_conjunction, N), N == 1-1.",
        @"said(after_an_if, N), N == 1-1.",
        @"said(after_a_negation, N), N == 1-1.",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheLastGoalRuns(bool compiled)
    {
        var engine = new PrologEngine();
        engine.IlPromotion.Threshold = compiled ? 1 : 0;
        engine.IlPromotion.BackgroundCompilation = false;
        engine.ConsultString(Corpus);
        for (int round = 0; round < 3; round++)
            foreach (string goal in Goals)
                Assert.True(engine.Query(goal).Success, "round " + round + ": " + goal);
        if (compiled) Assert.True(engine.IlPromotion.PromotedCount > 0, "nothing was compiled");
    }

    // A meta-call that is the last goal is still a last call: its clause's
    // frame is gone while it runs.
    [Fact]
    public void ALastMetaCall_KeepsNoFrame()
    {
        var engine = new PrologEngine();
        engine.IlPromotion.Threshold = 0;
        engine.ConsultString(Corpus);
        Assert.True(engine.Query("down(1000000).").Success);
    }
}
