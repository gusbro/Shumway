using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Arity has no exceptions. Under <c>arity_compat</c> a predicate of
/// Arity's fails where the standard has it raise an error for an argument it
/// cannot take, in each tier and inside a nested goal. Its arithmetic answers
/// <c>err</c> (<see cref="ArityArithmeticErrTests"/>) and raises under
/// <c>arithmetic_errors</c> set to <c>error</c>, a file or syntax error is as
/// <c>fileerrors/2</c> and <c>syntaxerrors/2</c> say, and a program's own
/// <c>throw/1</c> is caught as always.</summary>
public sealed class ArityNeverRaisesTests
{
    // Each goal is run from a clause of the program, so that compiled code
    // makes the call.
    private const string Program = @"
        :- use_module(library(coroutining)).
        t(arg) :- arg(x, f(a), _).
        t(functor) :- functor(_, _, _).
        t(functor_arity) :- functor(_, foo, -1).
        t(univ) :- _ =.. _.
        t(name) :- name(_, _).
        t(assert) :- assert(_).
        t(asserta) :- asserta((foo :- 1)).
        t(retract) :- retract(_).
        t(call) :- G = 1, call(G).
        t(op) :- op(a, xfx, x).
        t(sort) :- sort(a, _).
        t(keysort) :- keysort([a], _).
        t(string_search) :- string_search(_, abc, _).
        t(read_stream) :- read(f(x), _).
        t(close) :- close(_).
        t(ctr_set) :- ctr_set(a, 1).
        t(fileerrors) :- fileerrors(_, maybe).
        t(errcode) :- errcode(_, foo).
        t(erase) :- erase(a).
        t(clause) :- clause(_, _).
        t(put) :- put(-1).
        t(open_bound) :- open(f, read, s).
        t(assert_builtin) :- assert(arg(1, 2, 3)).
        t(op_comma) :- op(700, xfx, ',').
        t(clause_builtin) :- clause(arg(_, _, _), _).

        % The failure is a failure: the choice point before it is taken, and
        % what the predicate bound is undone.
        after(X) :- member(X, [1, 2, 3]), ( X < 3 -> functor(_, _, _) ; true ).
        nested(L) :- findall(X, (member(X, [1, 2, 3]), \+ arg(x, f(a), _)), L).
        guarded :- catch(arg(x, f(a), _), _, true).
        negated :- \+ arg(x, f(a), _).
        called :- G = arg(x, f(a), _), call(G).

        % A goal a binding wakes runs inside the unification: its failure is
        % the unification's, and a choice point it left is taken first.
        woken :- member(Y, [1, 2]), ( Y =:= 1 -> arg(x, f(a), _) ; true ).
        wake(R) :- freeze(X, woken), X = 1, R = done.
        refuse(R) :- freeze(X, arg(x, f(a), _)), ( X = 1 -> R = bound ; R = refused ).

        % What still raises.
        arithmetic :- _ is foo + 1.
        comparison :- 1 < a.
        thrown :- throw(mine).
        ";

    public static IEnumerable<object[]> Cases()
    {
        string[] names =
        {
            "arg", "functor", "functor_arity", "univ", "name", "assert", "asserta", "retract", "call", "op",
            "sort", "keysort", "string_search", "read_stream", "close", "ctr_set", "fileerrors",
            "errcode", "erase", "clause", "put", "open_bound", "assert_builtin", "op_comma",
            "clause_builtin",
        };
        foreach (string tier in new[] { "default", "tier0", "tier1" })
            foreach (string name in names)
                yield return new object[] { tier, name };
    }

    private static PrologEngine Engine(string tier, bool arity)
    {
        var e = new PrologEngine { Warnings = new StringWriter() };
        if (tier == "tier0") e.IlPromotion.Threshold = 0;
        if (tier == "tier1") { e.IlPromotion.Threshold = 1; e.IlPromotion.BackgroundCompilation = false; }
        Assert.True(e.Query("set_prolog_flag(arity_compat, true).").Success);
        e.ConsultString(Program);
        // The flag as the case wants it while the program runs.
        if (!arity) Assert.True(e.Query("set_prolog_flag(arity_compat, false).").Success);
        return e;
    }

    // Several times over: under tier1 the first calls promote the clause.
    private static void HoldsEachTime(PrologEngine e, string goal)
    {
        for (int i = 0; i < 4; i++) Assert.True(e.Query(goal).Success, goal);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void APredicateOfArity_FailsOnAnArgumentItCannotTake(string tier, string name)
    {
        HoldsEachTime(Engine(tier, arity: true), $@"\+ t({name}).");
        // Without the mode the same call raises: the case is one of an error.
        HoldsEachTime(Engine(tier, arity: false), $"catch((t({name}), fail), error(_, _), true).");
    }

    [Theory]
    [InlineData("default")]
    [InlineData("tier0")]
    [InlineData("tier1")]
    public void TheFailure_IsAFailure(string tier)
    {
        var e = Engine(tier, arity: true);
        HoldsEachTime(e, "findall(X, after(X), L), L == [3].");
        HoldsEachTime(e, "nested(L), L == [1, 2, 3].");
        HoldsEachTime(e, @"\+ guarded, negated, \+ called.");
        // From the top level too, and inside a goal that runs goals.
        HoldsEachTime(e, @"\+ arg(x, f(a), _), \+ call(functor(_, _, _)), forall(member(_, [1, 2]), \+ name(_, _)).");
        HoldsEachTime(e, "( functor(_, _, _) -> R = raised ; R = failed ), R == failed.");
    }

    [Theory]
    [InlineData("default")]
    [InlineData("tier0")]
    [InlineData("tier1")]
    public void TheFailureOfAWokenGoal_IsTheUnifications(string tier)
    {
        var e = Engine(tier, arity: true);
        for (int i = 0; i < 4; i++)
        {
            // The answer is read from the solution: what follows the
            // unification in the clause ran.
            var woke = e.Query("wake(R).");
            Assert.True(woke.Success);
            Assert.Equal("done", AstTermRenderer.Render(woke["R"]!));
            var refused = e.Query("refuse(R).");
            Assert.True(refused.Success);
            Assert.Equal("refused", AstTermRenderer.Render(refused["R"]!));
        }
    }

    // A goal the engine runs inside another's run (a file's initialization
    // goal under a consult the program calls, a foreign predicate that calls
    // back) fails there: the choice point it left is taken inside it, and
    // what follows the outer call goes on.
    [Theory]
    [InlineData("default")]
    [InlineData("tier0")]
    [InlineData("tier1")]
    public void TheFailureInAGoalRunInsideAnother_StaysInsideIt(string tier)
    {
        string file = Path.Combine(Path.GetTempPath(), "shumway_arity_nested_" + Guid.NewGuid().ToString("N") + ".pl");
        File.WriteAllText(file,
            ":- dynamic(ran/1).\n"
            + ":- initialization(( member(Y, [1, 2]), ( Y =:= 1 -> arg(x, f(a), _) ; true ), assertz(ran(Y)) )).\n");
        try
        {
            var e = Engine(tier, arity: true);
            var loaded = e.Query($"consult('{file.Replace('\\', '/')}'), R = done.");
            Assert.True(loaded.Success);
            Assert.Equal("done", AstTermRenderer.Render(loaded["R"]!));
            Assert.True(e.Query("findall(Y, ran(Y), L), L == [2].").Success);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData("default")]
    [InlineData("tier0")]
    [InlineData("tier1")]
    public void ArithmeticUnderTheErrorSetting_AndAProgramsOwnBall_StillRaise(string tier)
    {
        var e = Engine(tier, arity: true);
        Assert.True(e.Query("set_prolog_flag(arithmetic_errors, error).").Success);
        HoldsEachTime(e, "catch((arithmetic, fail), error(type_error(evaluable, _), _), true).");
        HoldsEachTime(e, "catch((comparison, fail), error(type_error(evaluable, _), _), true).");
        HoldsEachTime(e, "catch(thrown, Ball, true), Ball == mine.");
    }

    // A file that is not there is a file error, which fails the call under
    // either setting of fileerrors/2; a term that does not parse is
    // syntaxerrors/2's, and raises under on.
    [Fact]
    public void FileAndSyntaxErrors_AreAsTheirSettingsSay()
    {
        var e = Engine("default", arity: true);
        e.Error = new StringWriter();
        Assert.True(e.Query(@"\+ catch(open('/no/such/folder/file.txt', read, _), _, true).").Success);
        Assert.True(e.Query(@"fileerrors(_, off), \+ open('/no/such/folder/file.txt', read, _), fileerrors(_, on).").Success);
        Assert.True(e.Query("catch((string_term('f(', _), fail), error(syntax_error(_), _), true).").Success);
    }
}
