using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The cut hook asks which cleanup handlers a barrier reaches, and it
/// asks far more often than it gets a yes. Walking every live handler each
/// time made a nest of setup_call_cleanup quadratic: 4,000 deep spent
/// 25,749,670 steps in that loop, about 1.6n squared.
///
/// <para>Registration level rises with registration order unless something
/// registers after backtracking below an older handler, which is noticed as it
/// happens. While it holds, the handlers a barrier can reach are a suffix, so
/// binary search finds where they start and the scan runs forward from there
/// -- forward, so the order they are enqueued in, which is the order they run
/// in, is exactly what it was.</para></summary>
public sealed class CleanupHandlerFireTests
{
    private static PrologEngine Engine()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.ConsultString("""
            :- dynamic(fired/1).
            nest(0, G) :- !, G.
            nest(N, G) :- M is N - 1,
                          setup_call_cleanup(true, nest(M, G), true).
            ord(0) :- !.
            ord(N) :- M is N - 1,
                      setup_call_cleanup(true, ord(M), assertz(fired(N))).
            """);
        return e;
    }

    /// <summary>Anti-vacuity first, because it is the thing that could break:
    /// cleanups run, exactly once each, in the order they did before --
    /// innermost out.</summary>
    [Fact]
    public void NestedCleanupsStillRunOnceAndInOrder()
    {
        var e = Engine();
        Assert.True(e.Query("ord(5).").Success);
        var sols = e.QueryAll("findall(N, fired(N), L).").ToList();
        Assert.Single(sols);
        // ToString is the canonical form; the order is what this pins.
        Assert.Equal(".(1,.(2,.(3,.(4,.(5,[])))))",
            sols[0]["L"]!.ToString()!.Replace(" ", ""));
    }

    /// <summary>A cleanup still fires on failure, on a throw, and on a cut,
    /// which are the three ways the hook is reached.</summary>
    [Fact]
    public void TheThreeFiringPathsAreUnchanged()
    {
        var e = Engine();
        Assert.True(e.Query(
            "\\+ setup_call_cleanup(true, fail, assertz(fired(onfail))), "
            + "fired(onfail).").Success);
        Assert.True(e.Query(
            "catch(setup_call_cleanup(true, throw(b), assertz(fired(onthrow))), "
            + "b, true), fired(onthrow).").Success);
        Assert.True(e.Query(
            "( setup_call_cleanup(true, member(_, [1,2]), "
            + "assertz(fired(oncut))) -> true ; true ), fired(oncut).").Success);
    }

    /// <summary>The nest end to end. Each level kept its cleanup as a clause of
    /// a dynamic predicate, asserted on the way in and retracted on the way
    /// out, and every few retracts walked the whole stack. The handler holds
    /// the copy now, so a nest walks nothing, at any depth.</summary>
    [Fact]
    public void ANestOfCleanupsWalksNoStackForTheDatabase()
    {
        foreach (int n in new[] { 1_000, 4_000 })
        {
            var e = Engine();
            long words = e.ReleasePassWords, walked = e.ReclaimChoicePointsWalked;
            Assert.True(e.Query($"ord({n}).").Success);
            Assert.Equal(words, e.ReleasePassWords);
            Assert.Equal(walked, e.ReclaimChoicePointsWalked);
            // Anti-vacuity: every level's cleanup ran, once.
            var sols = e.QueryAll("findall(N, fired(N), L), length(L, K), sort(L, S), length(S, K).").ToList();
            Assert.Single(sols);
            Assert.Equal(n, (int)((Shumway.Compiler.Ast.IntTerm)sols[0]["K"]!).Value);
        }
    }
}
