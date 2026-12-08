using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-015, amendment of 2026-12-07: replace/2 with a clause
/// reference (assertz/2, clause/3) puts a clause of the same predicate where
/// the referenced one stood. The reference names the replacement from then
/// on, and a goal already running the predicate goes on seeing the old
/// clause. The code takes the clause in place, without rebuilding the
/// predicate.</summary>
public sealed class ReplaceClauseTests
{
    private const string Facts = @"
        :- dynamic f/1.
        fill(N) :- retractall(f(_)), forall(between(1, N, I), assertz(f(I))).
        all(L) :- findall(X, f(X), L).
        ";

    private static PrologEngine Engine()
    {
        var engine = new PrologEngine();
        engine.ConsultString(Facts);
        return engine;
    }

    private static void Holds(PrologEngine engine, string goal)
        => Assert.True(engine.Query(goal).Success, goal);

    [Theory]
    [InlineData(1, "[10,2,3]")]
    [InlineData(2, "[1,20,3]")]
    [InlineData(3, "[1,2,30]")]
    public void TheClause_TakesTheOldOnesPlace(int which, string expected)
        => Holds(Engine(), $"fill(3), clause(f({which}), true, R), N is {which} * 10, "
            + $"replace(R, f(N)), all(L), L == {expected}.");

    [Fact]
    public void TheReference_NamesTheReplacement()
        => Holds(Engine(), @"fill(3), clause(f(2), true, R), replace(R, f(20)), replace(R, f(200)),
            all(L), L == [1,200,3], clause(H, B, R), H == f(200), B == true.");

    [Fact]
    public void ARule_CanReplaceAFact()
        => Holds(Engine(), @"fill(3), clause(f(2), true, R), replace(R, (f(X) :- X = 9)),
            all(L), L == [1,9,3].");

    [Fact]
    public void AGoalAlreadyRunning_SeesTheOldClause()
        => Holds(Engine(), @"fill(3),
            findall(X, (f(X), ( X == 1 -> clause(f(2), true, R), replace(R, f(20)) ; true )), During),
            During == [1,2,3], all(After), After == [1,20,3].");

    [Fact]
    public void AClauseOfAnotherPredicate_IsRefused()
        => Holds(Engine(), @"fill(3), clause(f(2), true, R), \+ replace(R, g(2)), all(L), L == [1,2,3].");

    [Fact]
    public void AnErasedReference_IsRefused()
        => Holds(Engine(), @"fill(3), clause(f(2), true, R), erase(R), \+ replace(R, f(20)), all(L), L == [1,3].");

    [Fact]
    public void ARecordedEntry_IsReplacedAsBefore()
        => Holds(Engine(), @"recordz(k, a, R), replace(R, b), findall(V, recorded(k, V), L), L == [b].");

    [Fact]
    public void ALargePredicate_TakesTheClauseInPlace()
    {
        var engine = Engine();
        long rebuilds = engine.ClausesInsertedByRebuild;
        Holds(engine, @"fill(2000),
            forall(between(1, 100, K), ( I is K * 10, clause(f(I), true, R), J is -I, replace(R, f(J)) )),
            f(-10), f(-1000), \+ f(10), all(L), length(L, 2000), nth1(10, L, -10), nth1(11, L, 11).");
        Assert.Equal(rebuilds, engine.ClausesInsertedByRebuild);
    }

    // Between the replaced clause and the live one before it are retired
    // clauses whose links the sweep has not re-made yet; the sweep then reads
    // the link the new clause hangs from.
    [Fact]
    public void TheClause_SurvivesTheSweepOfTheRetiredOnesBeforeIt()
    {
        var engine = Engine();
        long sweeps = engine.ChainReclaims;
        Holds(engine, @"fill(10), once(retract(f(4))), once(retract(f(5))),
            clause(f(6), true, R), replace(R, f(66)),
            once(retract(f(8))), once(retract(f(9))),
            all(L), L == [1,2,3,66,7,10].");
        Assert.True(engine.ChainReclaims > sweeps, "the sweep never ran");
        Holds(engine, "all(L), L == [1,2,3,66,7,10].");
    }

    // The indexed layout is not a chain the insertion can follow: the
    // predicate's code is rebuilt from the store once.
    [Fact]
    public void AnIndexedPredicate_IsRebuilt()
    {
        var engine = new PrologEngine();
        engine.JitIndexing.Threshold = 1;
        engine.ConsultString(":- dynamic kv/2.\n");
        foreach (var (k, v) in new[] { ("a", 1), ("b", 2), ("c", 3), ("d", 4) })
            Holds(engine, $"assertz(kv({k}, {v})).");
        Holds(engine, "kv(b, _).");
        Holds(engine, "kv(c, _).");
        long rebuilds = engine.ClausesInsertedByRebuild;
        Holds(engine, @"clause(kv(b, _), true, R), replace(R, kv(b, 20)),
            kv(b, V), V == 20, findall(K-W, kv(K, W), L), L == [a-1,b-20,c-3,d-4].");
        Assert.True(engine.ClausesInsertedByRebuild > rebuilds, "the indexed layout took the clause in place");
        Holds(engine, "kv(b, V), V == 20, \\+ kv(b, 2), kv(c, 3).");
    }

    // clause/3 reads a qualified head as clause/2 does: the module names the
    // predicate, and the clause's head is unified without it.
    [Theory]
    [InlineData("fill(3), clause(user:f(X), true, R), X == 1, clause(user:H, true, R), H == f(1).")]
    [InlineData("fill(3), findall(X, clause(user:f(X), true, _), L), L == [1,2,3].")]
    public void Clause3_TakesAQualifiedHead(string goal) => Holds(Engine(), goal);
}
