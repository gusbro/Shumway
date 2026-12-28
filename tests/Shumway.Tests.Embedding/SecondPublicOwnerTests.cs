using System;
using System.IO;
using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-008: a public predicate has one owner. The load that brings a
/// second one is refused, and the program there was goes on running.</summary>
public sealed class SecondPublicOwnerTests : LoadInAGoalBase
{
    private const string A = @":- module(pa).
:- public foo/1.
foo(a).", B = @":- module(pb).
:- public foo/1.
foo(b).
bar(1).";

    private PrologEngine WithA()
    {
        Directory.CreateDirectory(CaseDir);
        WriteFiles(new[] { "pa.pl", A, "pb.pl", B });
        var e = new PrologEngine();
        e.ConsultFile(Path.Combine(CaseDir, "pa.pl"));
        Assert.True(e.Query("foo(X), X == a.").Success);
        return e;
    }

    private static void StillRuns(PrologEngine e)
    {
        Assert.True(e.Query("findall(X, foo(X), L), L == [a].").Success);
        Assert.True(e.Query("catch(bar(_), error(existence_error(_, _), _), true).").Success);
    }

    [Fact]
    public void LoadedFromTheHost_IsRefused_NamingBothModules()
    {
        var e = WithA();
        var error = Assert.ThrowsAny<Exception>(() => e.ConsultFile(Path.Combine(CaseDir, "pb.pl")));
        Assert.Contains("foo/1", error.Message);
        Assert.Contains("'pa'", error.Message);
        Assert.Contains("'pb'", error.Message);
        StillRuns(e);
    }

    [Fact]
    public void LoadedByAGoal_RaisesAnErrorTheProgramCatches_AndTheCorrectedFileLoads()
    {
        var e = WithA();
        Assert.True(e.Query($"catch(consult('{Dir}/pb.pl'), error(_, _), fail) -> fail ; true.").Success);
        StillRuns(e);
        WriteFiles(new[] { "pb.pl", B.Replace("foo", "other") });
        Assert.True(e.Query($"consult('{Dir}/pb.pl'), other(X), X == b.").Success);
        Assert.True(e.Query("foo(X), X == a.").Success);
    }

    [Theory]
    [InlineData(@":- public foo/1.
foo(user).")]
    [InlineData(@":- module(pc).
:- public other/1.
:- public foo/1.
other(1).
foo(c).")]
    public void AnyTextThatDeclaresItAgain_IsRefused(string text)
    {
        var e = WithA();
        Assert.ThrowsAny<Exception>(() => e.ConsultString(text));
        StillRuns(e);
    }

    // The module that has it can be loaded again, and one that no longer
    // declares it leaves it free.
    [Fact]
    public void TheOwnerLoadsAgain_AndCanGiveItUp()
    {
        var e = WithA();
        e.ReconsultFile(Path.Combine(CaseDir, "pa.pl"));
        StillRuns(e);
        WriteFiles(new[] { "pa.pl", @":- module(pa).
:- public baz/1.
baz(a)." });
        e.ReconsultFile(Path.Combine(CaseDir, "pa.pl"));
        e.ConsultFile(Path.Combine(CaseDir, "pb.pl"));
        Assert.True(e.Query("foo(X), X == b, baz(Y), Y == a.").Success);
    }

    [Fact]
    public void BothDeclareItMultifile_BothLoad_AndAThirdThatDoesNotIsRefused()
    {
        static string Text(string m, bool multifile)
            => $":- module({m}).\n:- public mm/1.\n{(multifile ? ":- multifile mm/1.\n" : "")}mm({m}).";
        var e = new PrologEngine();
        e.ConsultString(Text("ma", true));
        e.ConsultString(Text("mb", true));
        Assert.True(e.Query("findall(X, mm(X), L), msort(L, [ma, mb]).").Success);
        Assert.ThrowsAny<Exception>(() => e.ConsultString(Text("mc", false)));
        Assert.True(e.Query("findall(X, mm(X), L), msort(L, [ma, mb]).").Success);
    }

    [Fact]
    public void ABundle_IsRefusedWhole()
    {
        var both = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(@":- module(pz).
:- public zed/1.
zed(1).", "pz"), ShmoCompiler.CompileSource(B, "pb") },
            EntryPoints = new[] { new PredicateRef("zed", 1), new PredicateRef("foo", 1) },
        });
        Assert.True(both.Success, string.Join("\n", both.Diagnostics.Select(d => d.Message)));
        var e = WithA();
        Assert.ThrowsAny<Exception>(() => e.LoadBundle(BundleReader.FromBytes(both.Bytes!)));
        StillRuns(e);
        Assert.True(e.Query("catch(zed(_), error(existence_error(_, _), _), true).").Success);
        var alone = new PrologEngine();
        alone.LoadBundle(BundleReader.FromBytes(both.Bytes!));
        Assert.True(alone.Query("zed(1), foo(X), X == b.").Success);
    }
}
