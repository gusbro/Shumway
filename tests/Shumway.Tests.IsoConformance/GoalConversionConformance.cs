using Shumway.Embedding;

namespace Shumway.Tests.IsoConformance;

/// <summary>
/// ISO 13211-1, §7.6.2 and §7.8.3 for a goal given as an argument: it becomes a
/// body when the construct is called, with what its variables hold by then. In a
/// clause the construct is compiled in place, which must not show.
/// </summary>
public class GoalConversionConformance
{
    private const string Clauses = @"
        neg(X) :- \+ (fail, X).
        neg_or(X) :- \+ (X, fail ; write(c)).
        neg_if(X) :- \+ (X -> fail ; write(c)).
        all(X) :- findall(1, (fail, X), _).
        all_or(X) :- findall(1, (X, fail ; write(c)), _).
        all_if(X) :- findall(1, (X ; write(c)), _).
        bag(X, L) :- bagof(Y, Z^(member(Z-Y, [1-a, 2-b]), X), L).
        each(X) :- forall((member(Y, [1,2]), X), (write(Y), X)).
        one(X) :- once((X, fail ; write(c))).
        try(X) :- catch((fail, X), foo, true).
        recover(X) :- catch(throw(a), _, (X, fail ; write(c))).
        ball(B) :- catch(throw(B), X, (write(a), X)).
        action(X) :- forall(member(X, [1,2]), (write(a), X)).
        meta(X) :- call((X, fail ; write(c))).
        t(G) :- catch((G -> write(yes) ; write(no)), error(type_error(T, _), _), write(T)).
        ";

    [Theory]
    [InlineData("neg(1)", "callable")]
    [InlineData("neg(true)", "yes")]
    [InlineData("neg(_)", "yes")]
    [InlineData("neg_or(!)", "yes")]
    [InlineData("neg_or(true)", "cno")]
    [InlineData("neg_or((!, fail))", "yes")]
    [InlineData("neg_or((!, fail -> true))", "cno")]
    [InlineData("neg_or(\\+ !)", "cno")]
    [InlineData("neg_if((!, fail))", "cno")]
    [InlineData("neg_if(1)", "callable")]
    [InlineData("all(1)", "callable")]
    [InlineData("all((true, 1))", "callable")]
    [InlineData("all_or(!)", "yes")]
    [InlineData("all_or((true -> !))", "yes")]
    [InlineData("all_or(member(_, [1,2]))", "cyes")]
    [InlineData("all_if((fail -> true))", "cyes")]
    [InlineData("all_if((true -> true))", "yes")]
    [InlineData("bag(1, _)", "callable")]
    [InlineData("bag(!, [a])", "yes")]
    [InlineData("bag(true, [a,b])", "yes")]
    [InlineData("each(true)", "12yes")]
    [InlineData("each(!)", "1yes")]
    [InlineData("each(3)", "callable")]
    [InlineData("one(!)", "no")]
    [InlineData("one(true)", "cyes")]
    [InlineData("try(1)", "callable")]
    [InlineData("recover(!)", "no")]
    [InlineData("recover(true)", "cyes")]
    [InlineData("recover(1)", "callable")]
    [InlineData("ball(1)", "callable")]
    [InlineData("ball(true)", "ayes")]
    [InlineData("action(_)", "callable")]
    [InlineData("meta(!)", "no")]
    [InlineData("neg([a])", "yes")]
    [InlineData("neg([a|b])", "yes")]
    [InlineData("neg(\"ab\")", "yes")]
    [InlineData("all([a])", "yes")]
    [InlineData("call((fail, [_|_]))", "no")]
    public void AGoalIsConvertedWhenTheConstructIsCalled(string goal, string written)
        => Writes(Clauses, goal, written);

    // ISO 7.8.9: the recovery is called, so its cut ends in it, wherever in it.
    [Theory]
    [InlineData("(m(X), !)")]
    [InlineData("(m(X), (true, ! ; true))")]
    [InlineData("(m(X), (X = 1 -> ! ; true))")]
    [InlineData("(m(X), (X = 1 *-> ! ; true))")]
    public void ACutInARecovery_CutsTheRecovery(string recovery)
        => Writes($@"
            m(1). m(2).
            r :- catch(throw(a), _, {recovery}), write(X), fail.
            r :- write(end).
            t(G) :- G.
            ", "r", "1end");

    // ISO 7.8.6 with the soft cut: what follows it cuts the clause it is in alone.
    [Theory]
    [InlineData("(atom(a) *-> true ; call(atom(X))), !, fail")]
    [InlineData("(atom(a) *-> var(X) ; atom(X)), !, fail")]
    [InlineData("\\+ ((atom(a) *-> var(_) ; call(atom(X))))")]
    public void ASoftCut_LeavesTheCallersAlternatives(string body)
        => Writes($@"
            p(X) :- q(X).
            p(1).
            p(2).
            q(X) :- {body}.
            r :- p(X), write(X), fail.
            r :- write(end).
            t(G) :- G.
            ", "r", "12end");

    // A goal that names a variable and compiles to nothing still makes it one.
    [Theory]
    [InlineData("(m(_) *-> X = X ; m(9))")]
    [InlineData("(m(9) *-> true ; X = X)")]
    [InlineData("(m(_) -> X = X ; m(9))")]
    [InlineData("(m(_), X = X ; m(9))")]
    public void AVariableOfABranch_IsOneAfterIt(string branch)
        => Writes($@"
            m(1).
            r :- {branch}, Y = X, var(Y), X = 3, write(Y).
            t(G) :- G.
            ", "r", "3");

    [Theory]
    [InlineData("all(a)", "list")]
    [InlineData("all([1|a])", "list")]
    [InlineData("all(1)", "list")]
    [InlineData("all([_|_])", "ranyes")]
    [InlineData("all(_)", "ranyes")]
    [InlineData("bag(a)", "list")]
    [InlineData("set(a)", "list")]
    [InlineData("late", "list")]
    public void AResultThatIsNoList_IsAnErrorBeforeTheGoalRuns(string goal, string written)
        => Writes(@"
            all(L) :- findall(X, (write(ran), X = 1), L).
            bag(L) :- bagof(X, (write(ran), X = 1), L).
            set(L) :- setof(X, (write(ran), X = 1), L).
            late :- L = a, findall(X, (write(ran), X = 1), L).
            t(G) :- catch((G -> write(yes) ; write(no)), error(type_error(T, _), _), write(T)).
            ", goal, written);

    // ISO 7.6.2 where the variable is the first goal of the argument: a cut
    // in it has nothing of the argument to cut, and when it does not convert
    // the culprit is the argument as written, not the variable's value.
    [Theory]
    [InlineData("first(1)", "(1, fail)", "whole")]
    [InlineData("first((fail, 1))", "((fail, 1), fail)", "whole")]
    [InlineData("first(true)", "_", "yes")]
    [InlineData("first(fail)", "_", "yes")]
    [InlineData("first(!)", "_", "yes")]
    [InlineData("first((member(_, [a,b]), !))", "_", "yes")]
    [InlineData("first((true ; fail))", "_", "yes")]
    [InlineData("first((true -> fail))", "_", "yes")]
    [InlineData("deep(1)", "((1, true), fail)", "whole")]
    [InlineData("deep(true)", "_", "yes")]
    [InlineData("all1(1)", "(1, true)", "whole")]
    [InlineData("all1(true)", "_", "[k]yes")]
    [InlineData("all1(!)", "_", "[k]yes")]
    [InlineData("all1(member(_, [a,b]))", "_", "[k,k]yes")]
    [InlineData("all1((member(_, [a,b]), !))", "_", "[k]yes")]
    [InlineData("bag1(1)", "(1, member(_-_, [1-a, 2-b]))", "whole")]
    [InlineData("bag1(true)", "_", "[a,b]yes")]
    [InlineData("each1(1)", "(1, member(_, [1,2]))", "whole")]
    [InlineData("each1(true)", "_", "12yes")]
    [InlineData("each1(!)", "_", "12yes")]
    [InlineData("one1(1)", "(1, write(c))", "whole")]
    [InlineData("one1(true)", "_", "cyes")]
    [InlineData("one1(!)", "_", "cyes")]
    [InlineData("try1(1)", "(1, write(c))", "whole")]
    [InlineData("try1(true)", "_", "cyes")]
    [InlineData("two1(1, true)", "(1, true, fail)", "whole")]
    [InlineData("two1(true, 1)", "(true, 1, fail)", "whole")]
    [InlineData("two1(true, !)", "_", "yes")]
    [InlineData("two1(member(_, [a,b]), !)", "_", "yes")]
    [InlineData("same1(1)", "(1, 1, fail)", "whole")]
    [InlineData("same1(true)", "_", "yes")]
    [InlineData("wide(1, a, b, c, d, e, f, g)", "(1, a = b, c = d, e = f, g = g, fail)", "whole")]
    [InlineData("wide(true, a, a, c, c, e, e, g)", "_", "yes")]
    [InlineData("six(1, a, b, c, d, e, f)", "(1, a = b, c = d, e = f, fail)", "whole")]
    [InlineData("six(true, a, a, c, c, e, e)", "_", "yes")]
    [InlineData("used(1)", "(1, 1 == 1, fail)", "whole")]
    [InlineData("used(true)", "_", "yes")]
    public void AVariableThatIsTheFirstGoal_RunsAsCalled(string goal, string culprit, string written)
        => Runs(@"
            first(X) :- \+ (X, fail).
            deep(X) :- \+ ((X, true), fail).
            all1(X) :- findall(k, (X, true), L), write(L).
            bag1(X) :- bagof(Y, Z^(X, member(Z-Y, [1-a, 2-b])), L), write(L).
            each1(X) :- forall((X, member(Y, [1,2])), write(Y)).
            one1(X) :- once((X, write(c))).
            try1(X) :- catch((X, write(c)), foo, true).
            two1(X, Y) :- \+ (X, Y, fail).
            same1(X) :- \+ (X, X, fail).
            wide(X, A, B, C, D, E, F, G) :- \+ (X, A = B, C = D, E = F, G = G, fail).
            six(X, A, B, C, D, E, F) :- \+ (X, A = B, C = D, E = F, fail).
            used(X) :- \+ (X, X == X, fail).
            t(G, P) :- catch((G -> write(yes) ; write(no)), error(type_error(callable, C), _),
                             ( C = P -> write(whole) ; write(other(C)) )).
            ", $"t({goal}, {culprit})", written);

    // ISO 7.8.3: the culprit is the goal as the program wrote it, with its
    // own predicates under their names.
    [Theory]
    [InlineData("u(1)", "(1, own(3))")]
    [InlineData("v(1)", "(own(3), 1)")]
    [InlineData("f(1)", "(1, own(3))")]
    [InlineData("d(1)", "(own(1), (1 ; own(2)))")]
    [InlineData("n(1)", "(own(3), \\+ 1, findall(X, own(X), _), 1)")]
    public void TheCulprit_IsTheGoalAsWritten(string goal, string culprit)
        => Runs(@"
            own(1).
            u(G) :- call((G, own(3))).
            v(G) :- \+ (own(3), G).
            f(G) :- \+ (G, own(3)).
            d(G) :- call((own(1), (G ; own(2)))).
            n(G) :- \+ (own(3), \+ G, findall(X, own(X), _), G).
            t(G, P) :- catch(G, error(type_error(callable, C), _),
                             ( C =@= P -> write(same) ; write(other(C)) )).
            ", $"t({goal}, {culprit})", "same");

    private static void Writes(string clauses, string goal, string written)
        => Runs(clauses, $"t({goal})", written);

    private static void Runs(string clauses, string query, string written)
    {
        foreach (int threshold in new[] { 0, 1 })
        {
            var output = new StringWriter();
            var engine = new PrologEngine { Out = output };
            engine.IlPromotion.BackgroundCompilation = false;
            engine.IlPromotion.Threshold = threshold;
            engine.ConsultString(clauses);
            for (int round = 0; round < 2; round++)
            {
                output.GetStringBuilder().Clear();
                Assert.True(engine.Query(query + ".").Success);
                Assert.Equal(written, output.ToString());
            }
        }
    }
}
