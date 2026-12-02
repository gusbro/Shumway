using System.Text;
using System.Threading;
using Shumway.Compiler.Ast;
using Shumway.Compiler.Parsing;
using Xunit;

namespace Shumway.Tests.Compiler;

/// <summary><see cref="CompoundTerm.ToString"/> and
/// <see cref="CompoundTerm.Equals"/> called themselves once for each
/// argument, so a list went one call deeper for each element. A test that
/// wrote a list of 2,000 elements ran out of stack on a CI runner. Each test
/// here runs on a thread with a small stack.</summary>
public class TermWalkDepthTests
{
    private const int Length = 100_000;

    private static void OnSmallStack(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception e) { failure = e; }
        }, 256 * 1024);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static Term List(int length, int last)
    {
        Term list = new AtomTerm("[]");
        for (int i = length - 1; i >= 0; i--)
            list = new CompoundTerm(".", new[] { i == length - 1 ? new IntTerm(last) : new IntTerm(i), list });
        return list;
    }

    private static Term Tree(int depth, string leaf)
        => depth == 0
            ? new AtomTerm(leaf)
            : new CompoundTerm("t", new[] { Tree(depth - 1, leaf), Tree(depth - 1, leaf) });

    // The text as the recursive version wrote it.
    private static string Recursive(Term t)
        => t is CompoundTerm { Args.Length: > 0 } c
            ? $"{c.Functor}({string.Join(", ", c.Args.Select(Recursive))})"
            : t.ToString()!;

    [Theory]
    [InlineData(@"f(a, g(b, 1), [], ""ab"", X, 2.5, -3).")]
    [InlineData(@"p :- q(X), \+ r([X, Y | T], {a, b}), 'q w'(1 + 2 * 3).")]
    [InlineData(@"t(f(g(h(i))), [[1], [2, [3]]], x).")]
    public void TermsWriteAsBefore(string text)
    {
        foreach (var clause in new ClauseReader(text).ReadAll())
            Assert.Equal(Recursive(clause.Term), clause.Term.ToString());
    }

    [Fact]
    public void ACompoundWithNoArgumentsWritesItsName()
    {
        var t = new CompoundTerm("f", new Term[] { new CompoundTerm("g", System.Array.Empty<Term>()), new AtomTerm("a") });
        Assert.Equal(Recursive(t), t.ToString());
        Assert.Equal("f(g, a)", t.ToString());
    }

    [Fact]
    public void ALongListWritesOnASmallStack()
    {
        var expected = new StringBuilder();
        for (int i = 0; i < Length; i++) expected.Append(".(").Append(i).Append(", ");
        expected.Append("[]").Append(')', Length);
        string? written = null;
        OnSmallStack(() => written = List(Length, Length - 1).ToString());
        Assert.Equal(expected.ToString(), written);
    }

    [Fact]
    public void LongListsCompareOnASmallStack()
    {
        bool same = false, lastDiffers = true, shorter = true;
        OnSmallStack(() =>
        {
            same = List(Length, -1).Equals(List(Length, -1));
            lastDiffers = List(Length, -1).Equals(List(Length, -2));
            shorter = List(Length, -1).Equals(List(Length - 1, -1));
        });
        Assert.True(same);
        Assert.False(lastDiffers);
        Assert.False(shorter);
    }

    [Fact]
    public void TreesWithTwoCompoundArgumentsCompare()
    {
        Assert.True(Tree(12, "a").Equals(Tree(12, "a")));
        Assert.False(Tree(12, "a").Equals(Tree(12, "b")));
        var right = new CompoundTerm("t", new[] { Tree(3, "a"), Tree(3, "b") });
        Assert.False(new CompoundTerm("t", new[] { Tree(3, "a"), Tree(3, "a") }).Equals(right));
    }
}
