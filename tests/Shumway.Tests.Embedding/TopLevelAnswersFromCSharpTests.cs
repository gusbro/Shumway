using Shumway.Compiler.Ast;
using Shumway.Embedding;
using Shumway.TopLevel;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The two ways the user guide gives to get, from C#, the answer the
/// top level writes for a constrained variable (as asked in #306): a
/// <see cref="Solution"/> holds bindings, and a variable that is only
/// constrained has none.</summary>
public sealed class TopLevelAnswersFromCSharpTests
{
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
}
