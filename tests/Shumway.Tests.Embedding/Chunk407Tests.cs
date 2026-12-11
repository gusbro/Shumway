using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// Chunk 407 (Phase 29, ADR-021 candidate #2) — conservative meta-wrapper
/// unfolding (<c>MetaWrapperUnfold</c>). User-defined control wrappers
/// (the Arity-compat shapes of <c>ifthen/2</c>, <c>ifthenelse/3</c>, not-via-cut-fail,
/// under names of their own: the prelude defines those two, ADR-059)
/// called with statically-known goals are unfolded into inline if-then-else at
/// the call site. These tests pin the semantics through the public engine —
/// the same programs must behave identically whether or not the unfold fires,
/// so every case here encodes the wrapper contract, including the edges where
/// a naive unfold would diverge (then-goal failure, cut opacity, lazy type
/// errors, runtime meta-calls to the wrapper's standalone form).
/// </summary>
public class Chunk407Tests
{
    private static PrologEngine Make(string source)
    {
        var engine = new PrologEngine();
        engine.ConsultString(source);
        return engine;
    }

    // ----- T2: Blint-style if_then/2 (C -> !, T  +  catch-all) -----

    private const string IfThen =
        "if_then(X,Y) :- X -> !, Y.\n"
        + "if_then(_,_) :- !.\n"
        + ":- dynamic hit/1.\n";

    [Fact]
    public void IfThen_CondSucceeds_RunsThen()
    {
        var e = Make(IfThen + "go :- if_then(true, assertz(hit(yes))).\n");
        Assert.True(e.Query("go.").Success);
        Assert.True(e.Query("hit(yes).").Success);
    }

    [Fact]
    public void IfThen_CondFails_SkipsThen_Succeeds()
    {
        var e = Make(IfThen + "go :- if_then(fail, assertz(hit(no))).\n");
        Assert.True(e.Query("go.").Success);
        Assert.False(e.Query("hit(no).").Success);
    }

    [Fact]
    public void IfThen_ThenFails_WholeCallFails()
    {
        // The committed branch: C succeeded -> T's failure must FAIL the call
        // (the catch-all was cut away). A naive (C, T ; true) unfold would
        // wrongly succeed here.
        var e = Make(IfThen + "go :- if_then(true, fail).\n");
        Assert.False(e.Query("go.").Success);
    }

    [Fact]
    public void IfThen_CondCommitsFirstSolution()
    {
        // C = member-like generator: if_then commits to C's first solution;
        // backtracking into go/1 must not re-enter the condition.
        var e = Make(IfThen
            + "pick(1).\npick(2).\npick(3).\n"
            + "go(X) :- if_then(pick(X), true).\n");
        var all = e.QueryAll("go(X).").ToList();
        Assert.Single(all);
        Assert.Equal(1, all[0].Get<int>("X"));
    }

    [Fact]
    public void IfThen_CutInsidePassedGoal_StaysOpaque()
    {
        // A ! inside the goal the caller passes is opaque both ways (meta-call
        // barrier / ISO condition opacity): the caller's own choice points
        // survive. outer/1 enumerates both solutions.
        var e = Make(IfThen
            + "pick(1).\npick(2).\n"
            + "outer(X) :- pick(X), if_then((true, !), true).\n");
        var all = e.QueryAll("outer(X).").ToList();
        Assert.Equal(2, all.Count);
    }

    [Fact]
    public void ACutInTheThenOrElseGoal_StaysInTheWrapper()
    {
        // The wrapper runs the goal it is given as call/1 runs it: a cut in
        // the goal cuts no further. Unfolded, the goal would sit in the
        // caller's then or else branch, where a cut cuts the caller's clause.
        var e = Make(IfThen
            + "if_then_else(X,Y,Z) :- X -> Y ; Z.\n"
            + "pick(1).\npick(2).\npick(3).\n"
            + "by_then(X) :- pick(X), if_then(X >= 2, !).\n"
            + "by_else(X) :- pick(X), if_then_else(X < 2, true, (true, !)).\n");
        Assert.Equal(3, e.QueryAll("by_then(X).").Count());
        Assert.Equal(3, e.QueryAll("by_else(X).").Count());
    }

    [Fact]
    public void IfThen_CommaCutVariant_SameSemantics()
    {
        var e = Make(
            "andthen(X,Y) :- X, !, Y.\n"
            + "andthen(_,_) :- !.\n"
            + "go1 :- andthen(true, true).\n"
            + "go2 :- andthen(fail, fail).\n"
            + "go3 :- andthen(true, fail).\n");
        Assert.True(e.Query("go1.").Success);
        Assert.True(e.Query("go2.").Success);
        Assert.False(e.Query("go3.").Success);
    }

    // ----- T1: single-clause pure-control wrappers -----

    [Fact]
    public void IfThenElse_BothBranches()
    {
        var e = Make(
            "if_then_else(X,Y,Z) :- X -> Y ; Z.\n"
            + ":- dynamic got/1.\n"
            + "go(C) :- if_then_else(C, assertz(got(then)), assertz(got(else))).\n");
        Assert.True(e.Query("go(true).").Success);
        Assert.True(e.Query("got(then).").Success);
        Assert.False(e.Query("got(else).").Success);
        Assert.True(e.Query("retractall(got(_)), go(fail).").Success);
        Assert.True(e.Query("got(else).").Success);
    }

    [Fact]
    public void OrElse_SingleClauseDisjunction()
    {
        var e = Make(
            "orelse(X,Y) :- X ; Y.\n"
            + "go(R) :- orelse(R = a, R = b).\n");
        var all = e.QueryAll("go(R).").ToList();
        Assert.Equal(2, all.Count);   // both disjuncts enumerable
    }

    // ----- T3: negation-by-cut-fail -----

    [Fact]
    public void NotViaCutFail_BothOutcomes()
    {
        var e = Make(
            "mynot(X) :- X, !, fail.\n"
            + "mynot(_).\n"
            + "yes :- mynot(fail).\n"
            + "no :- mynot(true).\n");
        Assert.True(e.Query("yes.").Success);
        Assert.False(e.Query("no.").Success);
    }

    // ----- guards: where the unfold must not change behaviour -----

    [Fact]
    public void VariableGoalArg_StillDispatchesAtRuntime()
    {
        // The call site passes a variable goal — no unfold; the wrapper's
        // standalone form must meta-call it.
        var e = Make(IfThen + "go(G) :- if_then(G, assertz(hit(ran))).\n");
        Assert.True(e.Query("go(true).").Success);
        Assert.True(e.Query("hit(ran).").Success);
    }

    [Fact]
    public void RuntimeMetaCall_ReachesStandaloneWrapper()
    {
        // call/1 with a runtime-built wrapper goal: the wrapper predicate must
        // still exist standalone even when every static site was unfolded.
        var e = Make(IfThen + "go :- if_then(true, true).\n");
        Assert.True(e.Query("G = if_then(true, assertz(hit(meta))), call(G).").Success);
        Assert.True(e.Query("hit(meta).").Success);
    }

    [Fact]
    public void NonCallableArg_KeepsLazyTypeError()
    {
        // if_then(1, true): the original raises type_error(callable) at run time
        // inside the wrapper. The unfold skips non-callable args, so the error
        // surfaces exactly as before (catchable, not a compile-time failure).
        var e = Make(IfThen + "go :- if_then(1, true).\n");
        Assert.True(e.Query("catch(go, error(type_error(callable, _), _), true).").Success);
    }

    [Fact]
    public void NonTemplatePredicate_NotUnfolded()
    {
        // Three clauses / side-effecting body — not a wrapper; must behave as
        // plain clauses (first-solution semantics preserved).
        var e = Make(
            ":- dynamic log/1.\n"
            + "almost(X,Y) :- X -> !, Y.\n"
            + "almost(_,_) :- assertz(log(fallback)).\n"
            + "almost(_,_) :- !.\n"
            + "go :- almost(fail, true).\n");
        Assert.True(e.Query("go.").Success);
        Assert.True(e.Query("log(fallback).").Success);
    }

    [Fact]
    public void NestedWrapperArguments_UnfoldRecursively()
    {
        var e = Make(IfThen
            + "go :- if_then(true, if_then(true, assertz(hit(nested)))).\n");
        Assert.True(e.Query("go.").Success);
        Assert.True(e.Query("hit(nested).").Success);
    }

    [Fact]
    public void WrapperWithVarsSharedAcrossArgs_BindingsFlow()
    {
        // The condition binds X; the then-goal uses it — the unfolded
        // ( pick(X) -> use(X) ; true ) must see the binding.
        var e = Make(IfThen
            + "pick(7).\n"
            + "go(R) :- if_then(pick(X), R = X).\n");
        var s = e.Query("go(R).");
        Assert.True(s.Success);
        Assert.Equal(7, s.Get<int>("R"));
    }
}
