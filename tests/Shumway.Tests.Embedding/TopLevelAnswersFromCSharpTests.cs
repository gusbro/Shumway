using Shumway.Builtins;
using Shumway.Compiler.Ast;
using Shumway.Core;
using Shumway.Embedding;
using Shumway.TopLevel;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Getting, from C#, the answer the top level writes for a
/// constrained variable (as asked in #306), and going on from it: a
/// <see cref="Solution"/> holds the bindings and the residual goals, named
/// alike, and a later query takes the residual goals back.</summary>
public sealed class TopLevelAnswersFromCSharpTests
{
    static TopLevelAnswersFromCSharpTests()
    {
        BuiltinsRegistry.Register("$tla_gc_runs", 1,
            engine => engine.UnifyRegisterWithCell(0, Cell.Int(engine.HeapGcRuns)));
    }

    private static PrologEngine Clpfd()
    {
        var engine = new PrologEngine();
        engine.UseClpfd();
        return engine;
    }

    private static string? Domain(Solution s, string name)
    {
        foreach (Term g in s.Residues.Goals)
            if (g is CompoundTerm { Functor: "in", Args: [VarTerm v, var dom] } && v.Name == name)
                return dom.ToString();
        return "(none)";
    }

    [Fact]
    public void AnUnboundVariableReadsAsTheVariableOfTheQuery()
    {
        Solution s = new PrologEngine().Query(@"X = f(Y), Z = Y, _T = W, V = _T.");
        Assert.Equal("f(Y)", s["X"]!.ToString());
        Assert.Equal("Y", Assert.IsType<VarTerm>(s["Z"]).Name);
        // The first name the answer shows, and a `_` name only when it has no other.
        Assert.Equal("W", Assert.IsType<VarTerm>(s["_T"]).Name);
        Assert.Equal("W", Assert.IsType<VarTerm>(s["V"]).Name);
        Assert.Equal("X = f(Y), Z = Y, _T = W, V = W", s.ToString());
    }

    [Fact]
    public void TheResiduesNameTheVariablesAsTheBindingsDo()
    {
        var engine = Clpfd();
        Solution s = engine.Query(@"X #> 3, X #< 10, Y #= X + 1.");
        Assert.Equal("X", Assert.IsType<VarTerm>(s["X"]).Name);
        Assert.Equal("..(4, 9)", Domain(s, "X"));
        Assert.Equal("..(5, 10)", Domain(s, "Y"));
        Assert.Contains("X in 4..9", s.Residues.ToString());
        // What the user guide shows.
        Assert.Equal("X in 4..9, X+1#=Y, Y in 5..10", s.ToString());
        Assert.Equal("X", s["X"]!.ToString());
        var rendered = new List<string>();
        foreach (Term g in s.Residues.Goals)
            rendered.Add(AstTermRenderer.Render(g, 1200, engine.Operators));
        Assert.Equal(new[] { "X in 4..9", "X+1#=Y", "Y in 5..10" }, rendered);
    }

    /// <summary>Each answer of an enumeration has its own residues: the
    /// projection's bindings go on backtracking.</summary>
    [Fact]
    public void EachAnswerOfAnEnumerationHasItsOwnResidues()
    {
        var domains = new List<string?>();
        foreach (Solution s in Clpfd().QueryAll(@"( X in 1..3 ; X = 4 ; X in 5..6 )."))
            domains.Add(Domain(s, "X"));
        Assert.Equal(new[] { "..(1, 3)", "(none)", "..(5, 6)" }, domains);
    }

    /// <summary>The residues are part of the answer: a projection hook that
    /// throws raises from the query, as it raises from copy_term/3.</summary>
    [Fact]
    public void AProjectionHookThatThrowsRaisesFromTheQuery()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(@"assertz((attribute_goals(boommod, _, _, _) :- throw(boom))).").Success);
        var ex = Assert.Throws<ShumwayPrologException>(
            () => e.Query(@"put_attr(X, boommod, payload)."));
        Assert.Equal("boom", ex.Term.ToString());
    }

    /// <summary>The residues are computed after the goal: a catch/3 of the
    /// goal, still open on a choice point, does not see a projection hook's
    /// ball.</summary>
    [Fact]
    public void ACatchOfTheGoalDoesNotSeeAProjectionHooksBall()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(@"assertz((attribute_goals(boommod, _, _, _) :- throw(boom))).").Success);
        var ex = Assert.Throws<ShumwayPrologException>(
            () => e.Query(@"catch(( member(Y, [1, 2]), put_attr(X, boommod, Y) ), _, true)."));
        Assert.Equal("boom", ex.Term.ToString());
    }

    /// <summary>An attribute of a module with no projection hook: the
    /// projection's own catch/3 takes the existence error, between the answer
    /// and the host as inside a query, and there are no residues.</summary>
    [Fact]
    public void AnAttributeWithNoHookLeavesNoResidues()
    {
        var e = new PrologEngine();
        // The hook the projection tries raises, so the catch is reached.
        Assert.True(e.Query(@"catch(nohook306:attribute_goals(_, _, []), error(existence_error(_, _), _), E = caught), E == caught.").Success);
        Solution s = e.Query(@"put_attr(X, nohook306, v).");
        Assert.True(s.Success);
        Assert.True(s.Residues.IsEmpty);
    }

    /// <summary>The host holds the residues' cell across the projection, so
    /// the collector stands down while it runs: a hook's garbage_collect
    /// waits, and the answer reads the residues, named as the query names
    /// them.</summary>
    [Fact]
    public void TheCollectorStandsDownWhileTheResiduesAreProjected()
    {
        var e = new PrologEngine();
        Assert.True(e.Query(@"assertz((attribute_goals(gcmod306, N0, V, [gc306(V, N0, N)]) :- garbage_collect, '$tla_gc_runs'(N))).").Success);
        // garbage_collect runs a collection in the goal itself.
        Solution s = e.Query(@"'$tla_gc_runs'(A), garbage_collect, '$tla_gc_runs'(N0), N0 > A, put_attr(X, gcmod306, N0).");
        Assert.True(s.Success);
        var goal = Assert.IsType<CompoundTerm>(Assert.Single(s.Residues.Goals));
        Assert.Equal("gc306", goal.Functor);
        Assert.Equal("X", Assert.IsType<VarTerm>(goal.Args[0]).Name);
        Assert.Equal(Assert.IsType<IntTerm>(goal.Args[1]).Value, Assert.IsType<IntTerm>(goal.Args[2]).Value);
    }

    [Fact]
    public void AnAnswerWithNoConstraintHasNoResidues()
    {
        Solution s = Clpfd().Query(@"X = 1, Y = f(Z).");
        Assert.True(s.Residues.IsEmpty);
        Assert.Same(Residues.Empty, s.Residues);
        Assert.Equal("X = 1, Y = f(Z)", s.ToString());
    }

    [Fact]
    public void AConstraintOnAVariableTheAnswerDoesNotReachIsAResidue()
    {
        Solution s = Clpfd().Query(@"_ in 0..1.");
        Assert.False(s.Residues.IsEmpty);
        Assert.Contains(" in 0..1", s.Residues.ToString());
    }

    [Fact]
    public void EachQueryGoesOnFromTheResiduesOfTheOneBefore()
    {
        var engine = Clpfd();
        Solution s1 = engine.Query(@"X #> 3, X #< 10, Y #= X + 1.");
        Solution s2 = engine.Query(@"X #> 6.", s1.Residues);
        Assert.True(s2.Success);
        Assert.Equal("X in 7..9, X+1#=Y, Y in 8..10", s2.ToString());
        Assert.Equal("..(7, 9)", Domain(s2, "X"));
        // Y is not in the text of the query: the residues bring it.
        Assert.Equal("..(8, 10)", Domain(s2, "Y"));
        Assert.IsType<VarTerm>(s2["Y"]);

        Solution s3 = engine.Query(@"X #\= 8.", s2.Residues);
        var labelled = new List<string>();
        foreach (Solution s in engine.QueryAll(@"label([X, Y]).", s3.Residues))
            labelled.Add(s.ToString());
        Assert.Equal(new[] { "X = 7, Y = 8", "X = 9, Y = 10" }, labelled);
    }

    [Fact]
    public void AQueryTheResiduesRuleOutFails()
    {
        var engine = Clpfd();
        Solution s1 = engine.Query(@"X in 4..9.");
        Assert.False(engine.Query(@"X #> 20.", s1.Residues).Success);
        Assert.True(engine.Query(@"X #> 20.").Success);
    }

    [Fact]
    public void AVariableTheQueryDidNotNameStaysApartFromOneTheNextQueryNames()
    {
        var engine = Clpfd();
        Solution s1 = engine.Query(@"length(L, 1), L ins 0..1.");
        var goal = Assert.IsType<CompoundTerm>(Assert.Single(s1.Residues.Goals));
        string unnamed = Assert.IsType<VarTerm>(goal.Args[0]).Name;
        Assert.StartsWith("_G", unnamed);

        // A variable of the next query spelled the same is another variable:
        // shared, 5 would be out of 0..1 and the query would fail.
        Solution s2 = engine.Query(unnamed + " = 5.", s1.Residues);
        Assert.True(s2.Success);
        Assert.Equal("5", s2[unnamed]!.ToString());
        Assert.Equal("..(0, 1)", Assert.IsType<CompoundTerm>(Assert.Single(s2.Residues.Goals)).Args[1].ToString());
    }

    [Fact]
    public void ABindingThatHoldsAConstrainedVariableGoesOnWithTheResidues()
    {
        var engine = Clpfd();
        Solution s1 = engine.Query(@"length(L, 2), L ins 0..1, sum(L, #=, S), X = 3, Y = f(_).");
        Assert.Equal(new[] { "L" }, s1.Residues.Bindings.Keys);
        Assert.StartsWith("L = [", s1.Residues.ToString());

        Solution s2 = engine.Query(@"S #= 2.", s1.Residues);
        Assert.Equal(new[] { 1, 1 }, s2.Get<List<int>>("L"));
        Assert.Equal(2, s2.Get<int>("S"));
        // A binding the constraints do not reach starts again: X is not 3 here.
        Assert.True(engine.Query(@"X = 4.", s1.Residues).Success);
    }

    [Fact]
    public void ABindingGoesOnThroughAVariableItSharesWithOneThatGoes()
    {
        var engine = Clpfd();
        Solution s1 = engine.Query(@"L = [A, W], A in 0..1, K = g(W), M = h(V).");
        // L holds A, which is constrained; K holds W, which is in L; M holds
        // neither.
        Assert.Equal(new[] { "L", "K" }, s1.Residues.Bindings.Keys);
        Solution s2 = engine.Query(@"W = 5.", s1.Residues);
        Assert.Equal("g(5)", s2["K"]!.ToString());
        Assert.Equal("..(0, 1)", Domain(s2, "A"));
    }

    [Fact]
    public void AVariableBoundToAConstrainedOneGoesOnBoundToIt()
    {
        var engine = Clpfd();
        Solution s1 = engine.Query(@"X in 0..9, Y = X.");
        Assert.Equal("X", Assert.IsType<VarTerm>(Assert.Single(s1.Residues.Bindings).Value).Name);
        Solution s2 = engine.Query(@"Y #> 7.", s1.Residues);
        // One variable, under the first name of this query.
        Assert.Equal("..(8, 9)", Domain(s2, "Y"));
        Assert.Equal("Y", Assert.IsType<VarTerm>(s2["X"]).Name);
    }

    [Fact]
    public void ATopLevelRunGoesOnFromTheResiduesOfTheOneBefore()
    {
        var session = new TopLevelSession(Clpfd());
        Residues residues;
        using (var run = session.StartQuery(@"X #> 3, X #< 10, Y #= X + 1."))
        {
            Assert.True(run.MoveNext());
            residues = run.Residues;
            Assert.Equal(run.Current.Residues, residues);
        }
        using var next = session.StartQuery(@"X #> 6.", residues);
        Assert.True(next.MoveNext());
        string answer = next.Format(80);
        Assert.Contains("X in 7..9", answer);
        Assert.Contains("Y in 8..10", answer);
        // No variable of the top level's own in the bindings.
        foreach (string name in next.Current.Bindings.Keys)
            Assert.True(name is "X" or "Y", name);
    }

    [Fact]
    public void ASolutionHoldsNoConstraint()
    {
        var engine = new PrologEngine();
        engine.UseClpfd();
        Assert.IsType<VarTerm>(engine.Query("X in 3..5.")["X"]);
    }

    [Fact]
    public void ATopLevelSessionWritesTheAnswerOfTheTopLevel()
    {
        var engine = new PrologEngine();
        engine.UseClpfd();
        using var run = new TopLevelSession(engine).StartQuery("X in 3..5.");
        Assert.True(run.MoveNext());
        Assert.Equal("X in 3..5", run.Format(80));
    }

    [Fact]
    public void CopyTermGivesTheConstraintsAsGoals()
    {
        var engine = new PrologEngine();
        engine.UseClpfd();
        Solution s = engine.Query("X in 3..5, copy_term(X, X, Goals).");
        var x = Assert.IsType<VarTerm>(s["X"]);
        var list = Assert.IsType<CompoundTerm>(s["Goals"]);
        Assert.Equal(".", list.Functor);
        Assert.Equal(new AtomTerm("[]").ToString(), list.Args[1].ToString());
        var goal = Assert.IsType<CompoundTerm>(list.Args[0]);
        Assert.Equal(("in", 2), (goal.Functor, goal.Args.Length));
        Assert.Equal(x.ToString(), goal.Args[0].ToString());
        Assert.Equal("..(3, 5)", goal.Args[1].ToString());
    }

    [Fact]
    public void TheResiduesComeAsAListOfTermsToWorkWith()
    {
        var engine = new PrologEngine();
        engine.UseClpfd();
        Solution s = engine.Query("X #> 3, X #< 10, Y #= X + 1, copy_term([X, Y], [X, Y], Gs).");
        List<Term> constraints = s.Get<List<Term>>("Gs");
        foreach (Term c in constraints)
            Assert.NotEmpty(AstTermRenderer.Render(c, 1200, engine.Operators));

        // Among them, the domain of X, on the variable s["X"] names.
        var x = Assert.IsType<VarTerm>(s["X"]);
        Assert.Contains(constraints, c => c is CompoundTerm { Functor: "in", Args: [VarTerm v, var dom] }
            && v.Name == x.Name && dom.ToString() == "..(4, 9)");
    }
}
