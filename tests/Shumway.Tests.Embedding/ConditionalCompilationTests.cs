using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>Conditional compilation — <c>:- if(Cond) / :- elif(Cond) / :- else /
/// :- endif</c>. A first-class load-time feature (SWI, GProlog, SICStus): clauses
/// in an inactive branch are dropped. Conditions are evaluated against the current
/// engine state.</summary>
public sealed class ConditionalCompilationTests
{
    [Fact]
    public void IfTrue_IncludesBranch_ElseSkipped()
    {
        var e = new PrologEngine();
        e.ConsultString(
            ":- if(current_predicate(atom_length/2)).\n"   // a builtin — true
            + "p(taken).\n"
            + ":- else.\n"
            + "p(skipped).\n"
            + ":- endif.\n");
        Assert.True(e.Query("p(taken).").Success);
        Assert.False(e.Query("p(skipped).").Success);
    }

    [Fact]
    public void IfFalse_SkipsBranch_ElseIncluded()
    {
        var e = new PrologEngine();
        e.ConsultString("""
            :- if(current_predicate(no_such_predicate_xyz/9)).
            q(taken).
            :- else.
            q(else).
            :- endif.
            """);
        Assert.False(e.Query("q(taken).").Success);
        Assert.True(e.Query("q(else).").Success);
    }

    [Fact]
    public void Elif_FirstTrueBranchWins()
    {
        var e = new PrologEngine();
        e.ConsultString(
            ":- if(fail).\n"
            + "r(a).\n"
            + ":- elif(current_predicate(atom_length/2)).\n"   // true
            + "r(b).\n"
            + ":- elif(true).\n"
            + "r(c).\n"
            + ":- else.\n"
            + "r(d).\n"
            + ":- endif.\n");
        Assert.True(e.Query("findall(X, r(X), [b]).").Success);   // only the elif branch
        Assert.False(e.Query("r(a).").Success);
        Assert.False(e.Query("r(c).").Success);
        Assert.False(e.Query("r(d).").Success);
    }

    [Fact]
    public void Nested_InnerSkipped_WhenOuterSkipped()
    {
        var e = new PrologEngine();
        // Outer is false → the whole block (including the inner if's true branch)
        // is skipped.
        e.ConsultString("""
            :- if(fail).
            :- if(true).
            s(inner).
            :- endif.
            s(outer).
            :- else.
            s(elsebranch).
            :- endif.
            """);
        Assert.False(e.Query("s(inner).").Success);
        Assert.False(e.Query("s(outer).").Success);
        Assert.True(e.Query("s(elsebranch).").Success);
    }

    [Fact]
    public void ConditionBooleanCombinators()
    {
        var e = new PrologEngine();
        e.ConsultString("""
            :- if((current_predicate(atom_length/2), \+ current_predicate(nope_zzz/1))).
            t(yes).
            :- endif.
            """);
        Assert.True(e.Query("t(yes).").Success);
    }

    // A directive the reader applies as it reads (op/3, set_prolog_flag/2,
    // define/1) took effect in a skipped branch too: the reader read it before
    // the consult knew the branch was skipped.

    [Theory]
    [InlineData(":- op(700, xfx, ===>).", @"\+ current_op(_, _, ===>)")]
    [InlineData(":- set_prolog_flag(double_quotes, atom).",
        @"current_prolog_flag(double_quotes, F), F \== atom, g(X), \+ atom(X)")]
    [InlineData(":- define(kk = 42).", "h(kk)")]
    public void ADirectiveInASkippedBranchChangesNothing(string directive, string unchanged)
    {
        var e = new PrologEngine();
        e.ConsultString(":- if(fail).\n" + directive + "\n:- endif.\n"
            + "g(\"ab\").\nh(kk).\n");
        Assert.True(e.Query("g(_), h(_).").Success);   // not vacuous: the text loaded
        Assert.True(e.Query(unchanged + ".").Success);
    }

    [Fact]
    public void AnOperatorOfTheKeptBranchIsDefinedAndNotOneOfASkippedBranch()
    {
        var e = new PrologEngine { Warnings = new StringWriter() };
        e.ConsultString("""
            :- if(fail).
            :- op(700, xfx, ===>).
            :- elif(true).
            :- op(700, xfx, ~~>).
            :- if(fail).
            :- op(700, xfx, <~~).
            :- endif.
            :- else.
            :- op(700, xfx, <==).
            :- endif.
            f(a ~~> b).
            """);
        Assert.True(e.Query("f(T), T =.. ['~~>', a, b].").Success);
        Assert.True(e.Query(@"\+ current_op(_, _, ===>), \+ current_op(_, _, <~~), \+ current_op(_, _, <==).").Success);
    }

    [Fact]
    public void ACompileDefinesNoOperatorOfASkippedBranch()
    {
        string source = """
            :- if(fail).
            :- op(700, xfx, ===>).
            :- else.
            :- op(700, xfx, ~~>).
            :- endif.
            f(a ~~> b).
            """;
        Assert.True(ShmoCompiler.TryCompileSource(source).Success);
        var res = ShmoCompiler.TryCompileSource(source + "\ng(a ===> b).\n");
        var err = Assert.Single(res.Errors);
        Assert.Contains("===>", err.Message);
    }

    // A condition on a define: what the name stands for is compared, and
    // defined/1 asks for the name itself. Consulted and compiled the same.
    [Theory]
    [InlineData("version > 5", "new")]
    [InlineData("version =< 5", "old")]
    [InlineData("version =:= 7", "new")]
    [InlineData("level = high", "new")]
    [InlineData("level \\= high", "old")]
    [InlineData("defined(version)", "new")]
    [InlineData("defined(absent)", "old")]
    [InlineData("not(defined(absent))", "new")]
    [InlineData("(defined(version), version >= 7.0)", "new")]
    public void AConditionOnADefine_ChoosesTheBranch(string condition, string expected)
    {
        string source = ":- define(version = 7).\n:- define(level = high).\n"
            + $":- if({condition}).\nwhich(new).\n:- else.\nwhich(old).\n:- endif.\n";
        var e = new PrologEngine();
        e.ConsultString(source);
        Assert.Equal(expected, e.Query("which(W).")["W"]!.ToString());

        var compiled = ShmoCompiler.TryCompileSource(":- public which/1.\n" + source);
        Assert.True(compiled.Success);
        Assert.Empty(compiled.Warnings);
        var link = ShmoLinker.Link(new LinkConfig { Objects = new[] { compiled.Object! }, Library = true });
        Assert.True(link.Success);
        var linked = PrologEngine.FromBundle(BundleReader.FromBytes(link.Bytes!));
        Assert.Equal(expected, linked.Query("which(W).")["W"]!.ToString());
    }
}
