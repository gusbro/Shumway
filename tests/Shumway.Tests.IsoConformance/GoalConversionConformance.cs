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

    private static void Writes(string clauses, string goal, string written)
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
                Assert.True(engine.Query($"t({goal}).").Success);
                Assert.Equal(written, output.ToString());
            }
        }
    }
}
