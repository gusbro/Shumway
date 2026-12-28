using Shumway.Builtins;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

public partial class AbandonedGenerator
{
    public static int Opened, Closed;

    [PrologPredicate("abandoned_row/1", NonDeterministic = true)]
    public static IEnumerable<int> Row()
    {
        Opened++;
        try { for (int i = 1; i <= 3; i++) yield return i; }
        finally { Closed++; }
    }
}

/// <summary>
/// The choice points a goal leaves are gone when a caught exception passes
/// them, a builtin's and compiled code's included: none runs again for a
/// later goal, none hides one older than the catch, and each releases what it
/// holds. The same at the end of a query whose caller stopped asking.
/// </summary>
public sealed class AbandonedChoicePointTests
{
    // One more clause than a region takes in, so t/2 is called and compiled on
    // its own.
    private static readonly string ManyFacts = string.Concat(
        Enumerable.Range(0, 28).Select(i => "t(k" + i + ", true).\n"));

    private static readonly string Corpus = @"
        :- dynamic(f/1).
        :- dynamic(seen/1).
        :- dynamic(d/1).
        d(1). d(2). d(4). d(5).
        q(1). q(2). q(3).
        n(7). n(8). n(9).
        note(X) :- assertz(seen(X)).

        % A builtin's choice point under a later frame at its address.
        run(1) :- retract(f(X)), note(retracted(X)), throw(oops).
        run(2) :- q(X), X > 5.
        step(M) :- catch(run(M), _, true).
        retracts(L, S) :-
            retractall(f(_)), assertz(f(1)), assertz(f(2)), assertz(f(3)), retractall(seen(_)),
            ( step(1), step(2) -> L = succeeded ; findall(X, f(X), L) ),
            findall(X, seen(X), S).

        % The same with the alternative of a table of facts.
        p :- n(X), note(in_p(X)), throw(oops).
        go(1) :- p.
        go(2) :- d(X), note(d(X)), X > 5.
        gostep(M) :- catch(go(M), _, true).
        facts(L, S) :- retractall(seen(_)),
            ( gostep(1), gostep(2) -> L = succeeded ; L = failed ), findall(X, seen(X), S).

        % A choice point older than the catch.
        b :- n(_), throw(oops).
        g(X, G) :- n(X), catch(G, _, true).
        older(L) :- findall(X, g(X, b), L).
        older_builtin(L) :- findall(X, (between(1, 3, X), catch((between(1, 3, _), throw(a)), _, true)), L).
        r(X) :- n(X), throw(a).
        all(N) :- findall(K, (t(K, G), catch(G, _, true)), L), length(L, N).
        t(first, true).
        t(second, r(_)).
" + ManyFacts + @"

        loop(0).
        loop(N) :- N > 0, catch((between(1, 3, _), throw(x)), _, true), N1 is N - 1, loop(N1).
        cutting(0) :- !.
        cutting(N) :- catch((between(1, 3, _), throw(x)), _, true), !, N1 is N - 1, cutting(N1).

        thrown :- catch((abandoned_row(_), throw(x)), _, true).
        cut_off :- abandoned_row(_), !.
        ";

    private static int _depth;

    static AbandonedChoicePointTests()
    {
        StandardBuiltins.EnsureRegistered();
        BuiltinsRegistry.Register("$note_side_stack", 0, engine =>
        {
            _depth = engine.SideStackDepth;
            return true;
        });
    }

    private static PrologEngine Engine(bool compiled)
    {
        var engine = new PrologEngine();
        engine.IlPromotion.Threshold = compiled ? 1 : 0;
        engine.IlPromotion.BackgroundCompilation = false;
        engine.RegisterPredicates(typeof(AbandonedGenerator));
        engine.ConsultString(Corpus);
        return engine;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAbandonedGoalDoesNotRunAgain(bool compiled)
    {
        var engine = Engine(compiled);
        for (int round = 0; round < 4; round++)
        {
            Assert.Equal("[2,3]-[retracted(1)]", Answer(engine, "retracts(L, S), R = L-S"));
            Assert.Equal("failed-[in_p(7),d(1),d(2),d(4),d(5)]", Answer(engine, "facts(L, S), R = L-S"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChoicePointOlderThanTheCatchIsKept(bool compiled)
    {
        var engine = Engine(compiled);
        for (int round = 0; round < 4; round++)
        {
            Assert.Equal("[7,8,9]", Answer(engine, "older(R)"));
            Assert.Equal("[1,2,3]", Answer(engine, "older_builtin(R)"));
            Assert.Equal("30", Answer(engine, "all(R)"));
        }
    }

    // The fault ends the query with a success, before what follows the goal: the
    // answer is read from outside, not compared by the query.
    private static string Answer(PrologEngine engine, string goal)
    {
        var answer = engine.Query(goal + ", with_output_to(atom(A), writeq(R)).");
        Assert.True(answer.Success, goal);
        return answer.Bindings["A"].ToString()!.Trim('\'');
    }

    [Theory]
    [InlineData(false, "loop")]
    [InlineData(true, "loop")]
    [InlineData(false, "cutting")]
    [InlineData(true, "cutting")]
    public void ALoopThatCatchesLeavesNothingBehind(bool compiled, string loop)
    {
        var engine = Engine(compiled);
        for (int round = 0; round < 3; round++)
        {
            _depth = -1;
            Assert.True(engine.Query(loop + "(200), '$note_side_stack'.").Success);
            Assert.Equal(0, _depth);
        }
    }

    [Theory]
    [InlineData("thrown.")]
    [InlineData("cut_off.")]
    [InlineData("abandoned_row(X).")]
    [InlineData("abandoned_row(X), X > 1.")]
    [InlineData("abandoned_row(X), X > 5.")]
    public void AGeneratorIsClosed(string goal)
    {
        var engine = Engine(compiled: false);
        AbandonedGenerator.Opened = AbandonedGenerator.Closed = 0;
        engine.Query(goal);
        Assert.Equal((1, 1), (AbandonedGenerator.Opened, AbandonedGenerator.Closed));
        foreach (var _ in engine.QueryAll(goal)) break;
        Assert.Equal((2, 2), (AbandonedGenerator.Opened, AbandonedGenerator.Closed));
    }

    // Closed when the exception is caught, before the goals after the catch.
    [Fact]
    public void AGeneratorIsClosedByTheCatch()
    {
        var engine = Engine(compiled: false);
        AbandonedGenerator.Opened = AbandonedGenerator.Closed = 0;
        foreach (var _ in engine.QueryAll("thrown, repeat."))
        {
            Assert.Equal((1, 1), (AbandonedGenerator.Opened, AbandonedGenerator.Closed));
            break;
        }
    }
}
