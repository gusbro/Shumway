using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Wasm;

/// <summary>
/// What a soft cut's branches bind is bound after it, for every answer of the
/// condition; a variable one branch does not bind is unbound after that branch.
/// A cut in the condition of <c>-&gt;</c> or <c>*-&gt;</c> is local to it, and a
/// grammar body may have a soft cut.
/// </summary>
public sealed class SoftCutJoinOnTierTests
{
    private const string Corpus = """
        nd(1). nd(a). nd(f(_)).
        nop(_).
        a(1). a(2). a(3).
        list(0, []) :- !.
        list(N, [N|T]) :- N1 is N - 1, list(N1, T).
        else_binds(R) :- ( fail *-> true ; X = e ), R = X.
        then_binds(R) :- ( true *-> X = 1 ; true ), R = X.
        then_binds_not(R) :- ( fail *-> X = 1 ; true ), R = X.
        condition_binds(R) :- ( a(X) *-> true ; fail ), R = X.
        each_binds_one(R) :- ( a(X) *-> true ; Y = none ), nop(Y), R = X-Y.
        in_a_row(R) :- ( fail *-> X = 1 ; true ), ( true *-> Y = X ; Z = 2 ), nop(Z), X = 7, R = f(X, Y, Z).
        both(R) :- ( nd(X) *-> W = X ; W = none ), nop(W), R = W-X.
        inside(R) :- ( nd(X) *-> W = X ; W = none ), T = g(X), nop(T), R = W-T.
        collected(R) :- ( nd(X) *-> W = X ; W = none ), list(200, _), garbage_collect, list(20, _), T = g(X), nop(T), R = W-T.
        cut_in_condition(R) :- ( a(X), !, X > 1 -> R = then(X) ; R = else ).
        cut_in_soft(R) :- ( a(X), !, X > 1 *-> R = then(X) ; R = else ).
        cut_first(R) :- ( !, fail -> R = then ; R = else ).
        cut_no_else(R) :- ( ( a(X), !, X > 0 -> R = X ) ; R = after ).
        cut_soft_keeps(R) :- a(Y), ( a(X), ! *-> R = Y-X ; R = else ).
        cut_nested(R) :- ( ( a(X), !, X > 1 -> true ; X = 9 ) -> R = X ; R = else ).
        sc --> ( [a] *-> [b] ; [c] ).
        many --> ( any(_) *-> [z] ; [] ).
        any(X) --> [X].
        any(X) --> [X, _].
        only --> ( any(_) *-> [] ).
        grammar(R) :- findall(L, (member(L, [[a, b], [c], [a, c], [a], [z]]), phrase(sc, L)), R).
        grammar_many(R) :- findall(X, phrase(many, [a, z, z], X), R).
        grammar_only(R) :- findall(X, phrase(only, [a, z, z], X), R).
        grammar_run(R) :- B = ([a] *-> [b] ; [c]), findall(L, (member(L, [[a, b], [c], [a, c]]), phrase(B, L)), R).
        all(G, L) :- G =.. [_, X], findall(X, G, L).
        """;

    private static readonly (string Goal, string Answers)[] Goals =
    {
        ("else_binds", "[e]"),
        ("then_binds", "[1]"),
        ("then_binds_not", "[_]"),
        ("condition_binds", "[1,2,3]"),
        ("each_binds_one", "[1-_,2-_,3-_]"),
        ("in_a_row", "[f(7,7,_)]"),
        ("both", "[1-1,a-a,f(_)-f(_)]"),
        ("inside", "[1-g(1),a-g(a),f(_)-g(f(_))]"),
        ("collected", "[1-g(1),a-g(a),f(_)-g(f(_))]"),
        ("cut_in_condition", "[else]"),
        ("cut_in_soft", "[else]"),
        ("cut_first", "[else]"),
        ("cut_no_else", "[1]"),
        ("cut_soft_keeps", "[1-1,2-1,3-1]"),
        ("cut_nested", "[9]"),
        ("grammar", "[[[a,b],[c]]]"),
        ("grammar_many", "[[[z],[]]]"),
        ("grammar_only", "[[[z,z],[z]]]"),
        ("grammar_run", "[[[a,b],[c]]]"),
    };

    [Fact]
    public void TheBindingsAreThere()
    {
        var (tiered, _) = TieredEngine.Build(Corpus);
        for (int round = 0; round < 3; round++)
            foreach (var (goal, answers) in Goals)
                Assert.Equal((goal, answers), (goal, Answer(tiered, goal)));
    }

    // Read from outside the query, with the names of variables left out.
    private static string Answer(PrologEngine engine, string goal)
    {
        var answer = engine.Query("all(" + goal + "(_), R), with_output_to(atom(A), writeq(R)).");
        Assert.True(answer.Success, goal);
        return System.Text.RegularExpressions.Regex.Replace(
            answer.Bindings["A"].ToString()!.Trim('\''), @"_G?\w+", "_");
    }
}
