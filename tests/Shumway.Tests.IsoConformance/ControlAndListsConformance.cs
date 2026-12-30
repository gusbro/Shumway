using Shumway.Compiler.Ast;
using Shumway.Embedding;

namespace Shumway.Tests.IsoConformance;

/// <summary>
/// ISO 13211-1, §7.8 Control constructs and §8.10 List operations.
/// Covers <c>true/0</c>, <c>fail/0</c>, conjunction, disjunction,
/// if-then(-else), negation-as-failure (<c>\+/1</c>), cut (<c>!/0</c>),
/// plus the prelude's <c>member/2</c>, <c>append/3</c>, and
/// <c>length/2</c> from chunk 40 + chunk 43.
/// </summary>
public class ControlAndListsConformance
{
    private static Term Atom(string n) => new AtomTerm(n);
    private static Term Int(long v) => new IntTerm(v);

    // ---------- Control ----------

    [Fact]
    public void True_AlwaysSucceeds() =>
        Assert.True(new PrologEngine().Ask("true.").Success);

    [Fact]
    public void Fail_AlwaysFails() =>
        Assert.False(new PrologEngine().Ask("fail.").Success);

    [Fact]
    public void Conjunction()
    {
        var engine = new PrologEngine();
        Assert.True(engine.Ask("true, true.").Success);
        Assert.False(engine.Ask("true, fail.").Success);
        Assert.False(engine.Ask("fail, true.").Success);
    }

    [Fact]
    public void Disjunction()
    {
        var engine = new PrologEngine();
        Assert.True(engine.Ask("true ; fail.").Success);
        Assert.True(engine.Ask("fail ; true.").Success);
        Assert.False(engine.Ask("fail ; fail.").Success);
    }

    [Fact]
    public void Disjunction_EnumeratesBothBranches()
    {
        var engine = new PrologEngine();
        var sols = engine.AskAll("(X = a ; X = b).").ToList();
        Assert.Equal(2, sols.Count);
        Assert.Equal(Atom("a"), sols[0]["X"]);
        Assert.Equal(Atom("b"), sols[1]["X"]);
    }

    [Fact]
    public void IfThen_BranchTakenWhenConditionSucceeds()
    {
        var engine = new PrologEngine();
        Assert.True(engine.Ask("(true -> X = yes ; X = no), X == yes.").Success);
        Assert.True(engine.Ask("(fail -> X = yes ; X = no), X == no.").Success);
    }

    [Fact]
    public void Negation_AsFailure()
    {
        var engine = new PrologEngine();
        Assert.True(engine.Ask("\\+ fail.").Success);
        Assert.False(engine.Ask("\\+ true.").Success);
    }

    [Fact]
    public void Cut_CommitsToFirstChoice()
    {
        var engine = new PrologEngine();
        engine.ConsultString("""
            :- public maybe/1.
            maybe(yes).
            maybe(no).
            """);
        // Without cut: both clauses match X.
        Assert.Equal(2, engine.AskAll("maybe(X).").Count());
        // With cut after first match: only yes survives.
        Assert.Single(engine.AskAll("maybe(X), !.").ToList());
    }

    // ---------- Lists (prelude member/append/length) ----------

    [Fact]
    public void Member_FirstSolution()
    {
        var engine = new PrologEngine();
        Assert.Equal(Atom("a"), engine.Ask("member(X, [a, b, c]).")["X"]);
    }

    [Fact]
    public void Member_EnumeratesEverything()
    {
        var engine = new PrologEngine();
        var sols = engine.AskAll("member(X, [a, b, c]).").Select(s => s["X"]).ToList();
        Assert.Equal(new[] { Atom("a"), Atom("b"), Atom("c") }, sols);
    }

    [Fact]
    public void Append_JoinsTwoLists()
    {
        var engine = new PrologEngine();
        // append(+, +, ?)
        var sol = engine.Ask("append([1, 2], [3, 4], L).");
        Assert.True(sol.Success);
    }

    [Fact]
    public void Length_BothModes()
    {
        var engine = new PrologEngine();
        Assert.Equal(Int(3), engine.Ask("length([a, b, c], N).")["N"]);
        Assert.True(engine.Ask("length(L, 3), is_list(L).").Success);
    }

    [Fact]
    public void Length_AliasedNeighboursAreUndisturbed()
    {
        // length(L, L) itself is refused with a resource_error (the ISO
        // outcome -- pinned in ConformanceArcRegressionTests).
        // What this pin holds: the aliased shape's neighbours — a var
        // length that is an element is fine, and a nonvar non-integer
        // length still errors.
        var engine = new PrologEngine();
        Assert.True(engine.Ask("length([N|T], N), N == 1, T == [].").Success);
        Assert.True(engine.Ask(
            "catch(length([a|_], [a|_]), error(type_error(integer, _), _), true).").Success);
    }

    [Fact]
    public void Reverse_ReversesList()
    {
        var engine = new PrologEngine();
        // reverse/2 is a builtin (chunk 30-something).
        var sol = engine.Ask("reverse([1, 2, 3], R).");
        Assert.True(sol.Success);
    }

    [Fact]
    public void Findall_CutInGoal_StaysLocal()
    {
        // §7.8.3: a cut in the goal argument of findall/bagof is local to
        // the goal — it must stop the enumeration without killing the
        // driver's collect alternative. The static collect-loop rewrite
        // once spliced the goal bare and the cut escaped into the driver.
        var engine = new PrologEngine();
        Assert.True(engine.Ask(
            "findall(X, (member(X, [1,2,3]), !), L), L == [1].").Success);
        Assert.True(engine.Ask(
            "findall(X, (member(X, [1,2,3]), (X < 2 -> true ; !)), L), L == [1,2].").Success);
        Assert.True(engine.Ask(
            "bagof(X, (member(X, [1,2,3]), !), L), L == [1].").Success);
    }

    [Fact]
    public void Findall_RuleFormOverPartialList()
    {
        // length/2 over a partial list enumerates extensions; a cut in the
        // goal ends the enumeration keeping the last solution.
        var engine = new PrologEngine();
        Assert.True(engine.Ask(
            "findall(T-N, (length([1,2,3|T], N), (N < 6 -> true ; !)), L), "
            + "L = [[]-3, [_]-4, [_,_]-5, [_,_,_]-6].").Success);
    }

    [Fact]
    public void Length_IsoErrors()
    {
        var engine = new PrologEngine();
        Assert.True(engine.Ask(
            "catch(length(_, a), error(type_error(integer, a), _), true).").Success);
        // A non-list first argument fails rather than raising
        // type_error(list, _) — the de-facto standard (Neumerkel's length
        // case 4: length(2,0) is false); see LengthConformance.
        Assert.False(engine.Ask("length(a, _).").Success);
    }

    [Fact]
    public void NonCallableGoal_RaisesAtRuntime()
    {
        // A non-callable spliced into goal position (`{1^true}`-style
        // sources) must be a catchable runtime type_error(callable, _),
        // never a compile-time crash that kills the load. §7.6.2 converts
        // the whole construct, so the culprit is `(true,4)` — GNU agrees,
        // and the conversion fires before `true` runs.
        var engine = new PrologEngine();
        Assert.True(engine.Ask(
            "catch((true, 4), error(type_error(callable, (true, 4)), _), true).").Success);
    }

    [Fact]
    public void SoftCutIsABuiltInControlConstruct()
    {
        // The Logtalk conformity testers gate on predicate_property.
        var engine = new PrologEngine();
        Assert.True(engine.Ask(
            "findall(X, (member(X, [1,2]) *-> true ; fail), L), L == [1,2].").Success);
        Assert.True(engine.Ask("(fail *-> true ; X = e), X == e.").Success);
        Assert.True(engine.Ask("predicate_property('*->'(_,_), built_in).").Success);
        Assert.True(engine.Ask("\\+ current_predicate((',')/2).").Success);
    }
}
