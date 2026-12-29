using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>A delayed <c>dif/2</c> or <c>when/2</c> is described once, by the
/// first of the variables that watch it, which need not be the first variable
/// of its terms.</summary>
public class ResidualGoalOwnerTests
{
    private static PrologEngine Engine()
    {
        var e = new PrologEngine();
        e.ConsultString(":- use_module(library(coroutining)).\nran :- write(ran).\n");
        return e;
    }

    private static void Holds(string goal) => Assert.True(Engine().Query(goal).Success, goal);

    // The first variable of the terms is the same on both sides, or bound.
    [Theory]
    [InlineData("dif(g(A,B,C), g(A,c,d)), copy_term(B-C, _, Gs), length(Gs, 1).")]
    [InlineData("dif(g(A,B,C), g(A,c,d)), copy_term(A-B-C, _, Gs), length(Gs, 1).")]
    [InlineData("dif(f(A,B,E), f(C,D,F)), A = g(Q), C = g(Q), copy_term(B-D-E-F, _, Gs), length(Gs, 1).")]
    [InlineData("when((nonvar(A), nonvar(B)), ran), A = f(_), copy_term(A-B, _, Gs), length(Gs, 1).")]
    [InlineData("when((nonvar(A), nonvar(B)), ran), A = f(1), copy_term(A-B, _, Gs), length(Gs, 1).")]
    [InlineData("when(((nonvar(A) ; ground([])), nonvar(B)), ran), copy_term(A-B, _, Gs), length(Gs, 1).")]
    [InlineData("when((?=(A, B), nonvar(D)), ran), A = g(Q), B = g(Q), copy_term(A-B-D, _, Gs), length(Gs, 1).")]
    [InlineData("when((?=(A, B) ; nonvar(D)), ran), copy_term(A-B-D, _, Gs), length(Gs, 1).")]
    [InlineData("when(ground(A-B), ran), copy_term(A-B, _, Gs), length(Gs, 1).")]
    [InlineData("dif(X, Y), copy_term(X-Y, _, Gs), length(Gs, 1).")]
    [InlineData("dif(X, Y), dif(Y, Z), copy_term(X-Y-Z, _, Gs), length(Gs, 2).")]
    public void ACopy_HasTheGoalOnce(string goal) => Holds(goal);

    [Fact]
    public void AStoredTerm_KeepsItsConstraint()
    {
        Holds("dif(g(A,B,C), g(A,c,d)), bb_put(k, B-C), bb_get(k, P-Q), P = c, \\+ Q = d.");
        Holds("dif(g(A,B,C), g(A,c,d)), bb_put(k, B-C), bb_get(k, P-Q), P = c, Q = e.");
    }

    [Fact]
    public void AnAnswer_ShowsTheGoal()
    {
        Assert.Single(Engine().Query("dif(g(A,B,C), g(A,c,d)).").Residues.Goals);
        Assert.Single(Engine().Query("when((nonvar(A), nonvar(B)), ran), A = f(_).").Residues.Goals);
    }
}
