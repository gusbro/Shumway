using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// What a soft cut's branches bind is bound after it, for every answer of the
/// condition; a variable one branch does not bind is unbound after that branch.
/// A cut in the condition of <c>-&gt;</c> or <c>*-&gt;</c> is local to it, and a
/// grammar body may have a soft cut.
/// </summary>
public sealed class SoftCutJoinTests
{
    private const string Corpus = @"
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
        ";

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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    // The if-then-else and the disjunction inline too, as the soft cut is.
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TheBindingsAreThere(bool compiled, bool inlineIte)
    {
        var engine = new PrologEngine { EnableInlineIte = inlineIte };
        engine.IlPromotion.Threshold = compiled ? 1 : 0;
        engine.IlPromotion.BackgroundCompilation = false;
        foreach (string source in new[] { Corpus, Corpus.Replace("*->", "->") })
        {
            bool soft = source == Corpus;
            engine.ReconsultString(source);
            for (int round = 0; round < 3; round++)
                foreach (var (goal, answers) in Goals)
                {
                    string expected = soft ? answers : goal switch
                    {
                        "condition_binds" => "[1]",
                        "each_binds_one" => "[1-_]",
                        "both" => "[1-1]",
                        "inside" or "collected" => "[1-g(1)]",
                        "grammar_many" => "[[[z]]]",
                        "grammar_only" => "[[[z,z]]]",
                        _ => answers,
                    };
                    Assert.Equal((soft, goal, expected), (soft, goal, Answer(engine, goal)));
                }
        }
    }

    // Read from outside the query, with the names of variables left out.
    private static string Answer(PrologEngine engine, string goal)
    {
        var answer = engine.Query("all(" + goal + "(_), R), with_output_to(atom(A), writeq(R)).");
        Assert.True(answer.Success, goal);
        return System.Text.RegularExpressions.Regex.Replace(
            answer.Bindings["A"].ToString()!.Trim('\''), @"_G?\w+", "_");
    }

    // The clauses of a dynamic predicate are found by its code, where a soft
    // cut has an alternative of its own.
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void ADynamicPredicateKeepsItsClauses(int at, bool oneQuery)
    {
        const string Soft = "rate(X, R) :- ( special(X, R0) *-> R = R0 ; R = 1 ).\n";
        var facts = new List<string> { "rate(gold, 5).\n", "rate(silver, 3).\n" };
        facts.Insert(at, Soft);
        string[][] orders =
        {
            new[] { "asserta(rate(p1, 7))", "assertz(rate(s1, 2))" },
            new[] { "assertz(rate(s1, 2))", "asserta(rate(p1, 7))" },
            new[] { "asserta(rate(p1, 7))", "asserta(rate(p2, 8))", "assertz(rate(s1, 2))", "assertz(rate(s2, 4))" },
            new[] { "retract(rate(gold, _))", "asserta(rate(p1, 7))", "assertz(rate(s1, 2))" },
        };
        foreach (string[] order in orders)
        {
            var engine = new PrologEngine();
            engine.ConsultString(":- dynamic(rate/2).\n" + string.Concat(facts)
                + "special(vip, 9).\nfirst(X-R) :- rate(X, R).\n");
            if (oneQuery) Assert.True(engine.Query(string.Join(", ", order) + ".").Success);
            else foreach (string goal in order) Assert.True(engine.Query(goal + ".").Success);
            for (int round = 0; round < 3; round++)
            {
                string expected = engine.Query(
                    "findall(X-R, (clause(rate(X, R), B), (B == true -> true ; X = vip, R = 9)), L), "
                    + "with_output_to(atom(A), writeq(L)).").Bindings["A"].ToString()!;
                Assert.Contains("vip-9", expected);
                Assert.Contains("s1-2", expected);
                Assert.Equal(expected, engine.Query(
                    "findall(X-R, rate(X, R), L), with_output_to(atom(A), writeq(L)).").Bindings["A"].ToString());
                Assert.Equal("5", order[0].StartsWith("retract", StringComparison.Ordinal)
                    ? "5" : engine.Query("rate(gold, R0), R0 \\== 1, with_output_to(atom(R), write(R0)).").Bindings["R"].ToString()!.Trim('\''));
            }
        }
    }
}
