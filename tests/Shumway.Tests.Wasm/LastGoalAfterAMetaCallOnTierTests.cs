using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>The last goal of a clause runs after a goal held in a variable,
/// also when it has no arguments: a module hands some goals to the host,
/// whose meta-call goes back to the clause by its bytecode.</summary>
public sealed class LastGoalAfterAMetaCallOnTierTests
{
    private const string Corpus = """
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
        """;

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

    [Fact]
    public void TheLastGoalRuns()
    {
        var (tiered, _) = TieredEngine.Build(Corpus);
        for (int round = 0; round < 3; round++)
            foreach (string goal in Goals)
                Assert.True(tiered.Query(goal).Success, "round " + round + ": " + goal);
    }
}
