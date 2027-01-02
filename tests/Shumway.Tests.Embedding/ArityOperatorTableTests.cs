using System;
using System.IO;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Under arity_compat a text is read with the operators of the
/// dialect: the bit operators and the comparisons bind looser than <c>+</c>,
/// <c>-&gt;</c> tighter than a comma, a prefix minus looser than <c>*</c>.
/// The same text is another term, in a file, at run time and in a compiled
/// program; what is written reads back as it was.</summary>
public sealed class ArityOperatorTableTests
{
    private static PrologEngine Engine(bool arity)
    {
        var e = new PrologEngine { Out = new StringWriter() };
        if (arity) e.ConsultString(":- set_prolog_flag(arity_compat, true).\n");
        return e;
    }

    private static string Shape(PrologEngine e, string text)
    {
        try
        {
            var r = e.Query($"X = ({text}), with_output_to(atom(T), write_canonical(X)).");
            return r.Success ? r["T"]!.ToString()!.Trim('\'').Replace("\\'", "").Replace("'", "") : "no";
        }
        catch (Exception x) when (x is ShumwayPrologException or Shumway.Compiler.Parsing.ParseException)
        {
            return "syntax error";
        }
    }

    [Theory]
    [InlineData("12 /\\ 5 + 2", "/\\(12,+(5,2))", "+(/\\(12,5),2)")]
    [InlineData("1 << 3 + 1", "<<(1,+(3,1))", "+(<<(1,3),1)")]
    [InlineData("5 /\\ 4 =:= 4", "/\\(5,=:=(4,4))", "=:=(/\\(5,4),4)")]
    [InlineData("p, q -> r", ",(p,->(q,r))", "->(,(p,q),r)")]
    [InlineData("\\+ p -> q", "\\+(->(p,q))", "->(\\+(p),q)")]
    [InlineData("- p * q", "-(*(p,q))", "*(-(p),q)")]
    [InlineData("- p mod q", "-(mod(p,q))", "mod(-(p),q)")]
    [InlineData("p = q = r", "=(p,=(q,r))", "syntax error")]
    [InlineData("u is v < w", "is(u,<(v,w))", "syntax error")]
    [InlineData("p and q or r", "or(and(p,q),r)", "syntax error")]
    [InlineData("p -> q ; r", ";(->(p,q),r)", ";(->(p,q),r)")]
    [InlineData("\\+ p, q", ",(\\+(p),q)", ",(\\+(p),q)")]
    [InlineData("m:f/1", ":(m,/(f,1))", ":(m,/(f,1))")]
    [InlineData("2 ^ 3 ^ 4", "^(2,^(3,4))", "^(2,^(3,4))")]
    [InlineData("1 - -1", "-(1,-1)", "-(1,-1)")]
    [InlineData("f(and, or, case, not, mode, public)", "f(and,or,case,not,mode,public)", "f(and,or,case,not,mode,public)")]
    [InlineData("[p -> q, r | s]", ".(->(p,q),.(r,s))", "syntax error")]
    public void TheSameText_IsTheTermTheDialectReads(string text, string underTheMode, string standard)
    {
        Assert.Equal(underTheMode, Shape(Engine(arity: true), text));
        Assert.Equal(standard, Shape(Engine(arity: false), text));
    }

    [Theory]
    [InlineData("X is 12 /\\ 5 + 2", "4", "6")]
    [InlineData("X is 1 << 3 + 1", "16", "9")]
    [InlineData("A = 7, X is - A mod 2", "-1", "1")]
    public void AnExpression_IsComputedAsItIsRead(string goal, string underTheMode, string standard)
    {
        foreach (bool arity in new[] { true, false })
        {
            var r = Engine(arity).Query(goal + ".");
            Assert.True(r.Success, goal);
            Assert.Equal(arity ? underTheMode : standard, r["X"]!.ToString());
        }
    }

    // In a file: a clause is read as the dialect reads it.
    [Fact]
    public void AFile_IsReadWithTheDialectsOperators()
    {
        var e = new PrologEngine { Out = new StringWriter() };
        e.ConsultString(":- set_prolog_flag(arity_compat, true).\n"
            + "mask(X) :- X is 12 /\\ 5 + 2.\n"
            + "shape(T) :- T = (p, q -> r).\n"
            + "low(X, Y) :- Y is - X mod 2.\n");
        Assert.True(e.Query("mask(X), X == 4, shape(T), T = (_, (_ -> _)), low(7, Y), Y == -1.").Success);
    }

    [Theory]
    [InlineData("p, (q -> r)")]
    [InlineData("(p, q) -> r")]
    [InlineData("\\+ (p -> q)")]
    [InlineData("(\\+ p) -> q")]
    [InlineData("- (p * q)")]
    [InlineData("(- p) * q")]
    [InlineData("(5 /\\ 4) =:= 4")]
    [InlineData("5 /\\ (4 =:= 4)")]
    [InlineData("(1 << 3) + 1")]
    [InlineData("p = (q = r)")]
    [InlineData("(p = q) = r")]
    [InlineData("m:(p:-q)")]
    [InlineData("f(- 1, 1 - 1, a- -1, - (- a))")]
    [InlineData("[p -> q, (r, s) | t]")]
    public void WhatIsWritten_ReadsBackAsItWas(string text)
    {
        var e = Engine(arity: true);
        Assert.True(e.Query(
            $"X = ({text}), with_output_to(atom(A), writeq(X)), term_to_atom(Y, A), X == Y.").Success, text);
    }

    // The dialect writes a minus sign applied to a number as `- 1`, and reads
    // that text as the number: the one term that does not read back.
    [Fact]
    public void AMinusSignAppliedToANumber_IsWrittenAsTheDialectWritesIt()
    {
        var e = Engine(arity: true);
        Assert.True(e.Query(
            "X = -(1), compound(X), with_output_to(atom(A), writeq(X)), A == '- 1', "
            + "term_to_atom(Y, A), Y == -1.").Success);
    }

    [Fact]
    public void CurrentOp_AnswersTheDialectsTable()
    {
        var e = Engine(arity: true);
        Assert.True(e.Query("current_op(655, yfx, /\\), current_op(800, xfy, ->), current_op(500, fx, -), "
            + "current_op(600, xfx, <), current_op(900, fx, case), current_op(1150, fy, public).").Success);
        // What the standard adds and the dialect has not stays.
        Assert.True(e.Query("current_op(400, yfx, rem), current_op(1150, fx, dynamic).").Success);
    }

    [Fact]
    public void TurningTheModeOff_PutsTheStandardTableBack()
    {
        var e = Engine(arity: true);
        Assert.True(e.Query("set_prolog_flag(arity_compat, false).").Success);
        Assert.Equal("->(,(p,q),r)", Shape(e, "p, q -> r"));
        Assert.True(e.Query("current_op(500, yfx, /\\), current_op(1050, xfy, ->), current_op(200, fy, -), "
            + "\\+ current_op(_, _, case), \\+ current_op(_, _, and).").Success);
    }

    // A compiled program reads at run time what it wrote under the mode: the
    // bundle's load turns the dialect's operators on.
    [Fact]
    public void ALoadedBundle_ReadsWithTheDialectsOperators()
    {
        var compiled = ShmoCompiler.TryCompileSource(
            ":- public parse/2, mask/1.\n"
            + "parse(Text, Term) :- string_term(Text, Term).\n"
            + "mask(X) :- X is 12 /\\ 5 + 2.\n", arityCompat: true);
        Assert.True(compiled.Success);
        var link = ShmoLinker.Link(new LinkConfig { Objects = new[] { compiled.Object! }, Library = true });
        Assert.True(link.Success);
        var e = PrologEngine.FromBundle(BundleReader.FromBytes(link.Bytes!));
        Assert.True(e.Query("mask(X), X == 4.").Success);
        Assert.True(e.Query("parse($not p, q -> r$, T), T = (not(p), (q -> r)).").Success);
    }
}
