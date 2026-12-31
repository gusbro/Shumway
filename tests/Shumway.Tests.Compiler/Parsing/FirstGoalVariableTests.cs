using System.Collections.Generic;
using System.Linq;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Parsing;
using Xunit;

namespace Shumway.Tests.Compiler.Parsing;

/// <summary>A goal argument compiled in place tests the value of a variable
/// goal before it runs (<c>'$runs_as_called'/2</c>), except one that is the
/// first goal under conjunctions only: that one is called with the helper
/// that raises the error of the whole argument (ISO 7.6.2).</summary>
public class FirstGoalVariableTests
{
    private static List<Clause> Rewrite(string src) =>
        MetaTransform.Apply(new ClauseReader(src).ReadAll().ToList());

    private static int Count(List<Clause> clauses, string functor, int arity)
    {
        int found = 0;
        var work = new List<Term>(clauses.Select(c => c.Term));
        while (work.Count > 0)
        {
            Term t = work[^1];
            work.RemoveAt(work.Count - 1);
            if (t is not CompoundTerm c) continue;
            if (c.Functor == functor && c.Args.Length == arity) found++;
            work.AddRange(c.Args);
        }
        return found;
    }

    [Theory]
    [InlineData(@"p(X) :- \+ (X, fail).", 3)]
    [InlineData(@"p(X) :- \+ ((X, true), fail).", 3)]
    [InlineData(@"p(X, L) :- findall(Y, (X, Y = 1), L).", 3)]
    [InlineData(@"p(X, L) :- bagof(Y, Z^(X, q(Z, Y)), L).", 4)]
    [InlineData(@"p(X) :- forall((X, q(Y)), r(Y)).", 3)]
    [InlineData(@"p(X) :- once((X, q)).", 3)]
    [InlineData(@"p(X) :- catch((X, q), _, true).", 3)]
    [InlineData(@"p(X, A, B, C, D, E, F) :- \+ (X, q(A, B, C, D, E, F)).", 8)]
    public void TheFirstGoalIsCalledWithTheHelperOfItsArgument(string clause, int arity)
    {
        var rewritten = Rewrite(clause);
        Assert.Equal(0, Count(rewritten, "$runs_as_called", 2));
        Assert.Equal(1, Count(rewritten, "$call", arity));
        // The helper calls the argument as it was written.
        Assert.Contains(rewritten, c => c.Term is CompoundTerm
        {
            Functor: ":-",
            Args: [CompoundTerm head, CompoundTerm { Functor: "call", Args.Length: 1 }]
        } && Shumway.Core.GeneratedNames.HelperKind(head.Functor) == "whole"
            && head.Args.Length == arity - 1);
    }

    [Theory]
    // Left of a ;, under an if-then-else, after another goal, a goal twice,
    // and more variables than the call takes.
    [InlineData(@"p(X) :- \+ ((X, fail) ; q).")]
    [InlineData(@"p(X) :- \+ (X -> fail ; q).")]
    [InlineData(@"p(X) :- \+ (q, X).")]
    [InlineData(@"p(X) :- \+ (X, X, fail).")]
    [InlineData(@"p(X, A, B, C, D, E, F, G) :- \+ (X, q(A, B, C, D, E, F, G)).")]
    public void AnyOtherVariableGoalKeepsItsTest(string clause)
    {
        var rewritten = Rewrite(clause);
        Assert.True(Count(rewritten, "$runs_as_called", 2) >= 1);
        Assert.DoesNotContain(rewritten, c => c.Term is CompoundTerm { Functor: ":-", Args: [CompoundTerm head, _] }
            && Shumway.Core.GeneratedNames.HelperKind(head.Functor) == "whole");
    }

    [Fact]
    public void ASecondVariableGoalKeepsItsTestBesideTheFirst()
    {
        var rewritten = Rewrite(@"p(X, Y) :- \+ (X, Y, fail).");
        Assert.Equal(1, Count(rewritten, "$runs_as_called", 2));
        Assert.Equal(1, Count(rewritten, "$call", 3));
    }
}
