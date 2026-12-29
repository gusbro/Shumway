using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>CLP(R): what was posted about a variable holds for the value a
/// unification gives it, in whatever order the constraints were written, and
/// for the variable it is unified with.</summary>
public sealed class ClprBoundVariableTests
{
    private static PrologEngine Engine()
    {
        var e = new PrologEngine();
        Assert.True(e.Query("use_module(library(clpr)).").Success);
        return e;
    }

    // The variable an equation solves keeps the constraints it had before.
    [Theory]
    [InlineData("{Price >= 0, Total =:= Price * 1.1}, Price = -5")]
    [InlineData("{Total =:= Price * 1.1, Price >= 0}, Price = -5")]
    [InlineData("{X =\\= 2, Y =:= X + 1}, X = 2")]
    [InlineData("{Y =:= X + 1, X =\\= 2}, X = 2")]
    [InlineData("{X > 3, Y =:= X - 1}, X = Z, Z = 2")]
    [InlineData("{X*X =:= W}, {W > 10}, {Y =:= X - 1}, X = 2")]
    [InlineData("{X > 3}, {Y < 10}, X = Y, Y = 2")]
    [InlineData("{X > 3}, {Y < 10}, Y = X, Y = 12")]
    [InlineData("{X > 3, A =:= X + 1}, {Y < 10, B =:= Y + 1}, X = Y, Y = 2")]
    [InlineData("{X > 3, A =:= X + 1}, {Y < 10, B =:= Y + 1}, X = Y, Y = 12")]
    [InlineData("{X > 3, A =:= X + 1}, {Y < 3, B =:= Y + 1}, X = Y")]
    public void AValueTheConstraintsRefuse_Fails(string goal)
        => Assert.False(Engine().Query(goal + ".").Success, goal);

    [Theory]
    [InlineData("{Price >= 0, Price =< 100, Total =:= Price * 1.1}, findall(Price, member(Price, [-5, 50, 500]), L), L == [50]")]
    [InlineData("{Price >= 0, Total =:= Price * 2}, Price = 5, Total =:= 10")]
    [InlineData("{X > 3, Y =:= X - 1}, X = Z, Z = 5, Y =:= 4")]
    [InlineData("{X*X =:= W}, {W > 3}, {Y =:= X - 1}, X = 2, W =:= 4, Y =:= 1")]
    [InlineData("{X > 3, A =:= X + 1}, {Y < 10, B =:= Y + 1}, X = Y, Y = 5, A =:= 6, B =:= 6")]
    public void AValueTheyAdmit_IsTaken(string goal)
        => Assert.True(Engine().Query(goal + ".").Success, goal);
}
