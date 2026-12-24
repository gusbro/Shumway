using System.Collections.Generic;
using System.IO;
using Shumway.Embedding;
using Shumway.TopLevel;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-023, ADR-049: the snapshot a dynamic predicate is compiled as
/// has no bytecode of its own, so a clause guard in it cannot hand a goal
/// woken inside it to the interpreter. Such a predicate is compiled with the
/// choice point of each guard pushed at its clause, and gives the answers its
/// clause chain gives. Every goal here runs on an engine that compiles the
/// predicate and on one that never does.</summary>
public sealed class DynamicSnapshotGuardTests
{
    private static PrologEngine Engine(string clauses, int threshold, bool background)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.IlPromotion.Threshold = threshold;
        e.IlPromotion.BackgroundCompilation = background;
        e.ConsultString(":- use_module(library(coroutining)).\n:- dynamic(rate/2).\n" + clauses);
        return e;
    }

    // Every solution of the goal, as the top level prints it.
    private static string Solutions(PrologEngine e, string goal)
    {
        using var run = new TopLevelSession(e).StartQuery(goal);
        var all = new List<string>();
        while (run.MoveNext()) all.Add(run.Format(400));
        return all.Count == 0 ? "false" : string.Join(" ; ", all);
    }

    private static bool Compiled(PrologEngine e, string indicator)
    {
        Assert.True(e.IlPromotion.WaitForPendingPromotions(60_000), "promotion did not settle");
        foreach (int fid in e.IlPromotion.PromotedFunctorIds())
        {
            var (atomId, arity) = Shumway.Core.FunctorTable.Lookup(fid);
            string name = Shumway.Core.AtomTable.GetById(atomId)?.Name ?? "";
            if ($"{name[(name.LastIndexOf('$') + 1)..]}/{arity}" == indicator) return true;
        }
        return false;
    }

    // In each, a clause's head binds an argument and a test follows it: a
    // goal the binding woke is pending at the test.
    [Theory]
    [InlineData(@"rate(X, low) :- X < 10. rate(X, mid) :- X < 100. rate(_, high).", false)]
    [InlineData(@"rate(X, low) :- X < 10. rate(X, mid) :- X < 100. rate(_, high).", true)]
    // No argument to index on: the clauses are a chain.
    [InlineData(@"rate(X, V) :- V = low, X < 10, !. rate(X, V) :- V = mid, X < 100, !. rate(_, V) :- V = high.", false)]
    // A rule in front of facts: the clauses are indexed.
    [InlineData(@"rate(K, small) :- K < 3. rate(1, a). rate(2, b). rate(5, c).", false)]
    [InlineData(@"rate(K, small) :- K < 3. rate(1, a). rate(2, b). rate(5, c).", true)]
    [InlineData(@"rate(X, low) :- X < 10, !. rate(_, high).", false)]
    [InlineData(@"rate(X, low) :- integer(X). rate(_, high).", false)]
    public void ARuleThatTestsAfterItsHeadBinds_IsCompiledAndAnswersAsItsChain(string clauses, bool background)
    {
        var chain = Engine(clauses, threshold: 0, background);
        var compiled = Engine(clauses, threshold: 8, background);
        const string hot = "forall(between(1, 100, I), (K is I mod 7, (rate(K, _) -> true ; true))).";
        Assert.True(compiled.Query(hot).Success);
        Assert.True(Compiled(compiled, "rate/2"), "the predicate was not compiled");
        Assert.False(Compiled(chain, "rate/2"));
        // The goal the head woke ran, and the test after it read what it bound.
        Assert.Contains("X = 1", Solutions(chain, "freeze(V, X = 1), rate(X, V)."));
        foreach (string goal in new[]
        {
            "rate(1, V).", "rate(5, V).", "rate(50, V).", "rate(500, V).",
            // The head binds V, which wakes the goal that binds X, and the test reads X.
            "freeze(V, X = 1), rate(X, V).",
            "freeze(V, X = 50), rate(X, V).",
            "freeze(V, V \\== low), rate(5, V).",
            hot,
        })
            Assert.Equal(Solutions(chain, goal), Solutions(compiled, goal));
        Assert.True(Compiled(compiled, "rate/2"), "the predicate did not stay compiled");
    }
}
