using System;
using Shumway.Compiler.Il;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>ADR-011, clause selection amendment, with ADR-061's continuation
/// methods: they land after the delegate they belong to is installed, and
/// the table of compiled code a query starts with takes the entry that
/// routes to them where they land, with no walk of the program after.</summary>
[Collection("exclusive")]
[Trait("Concurrency", "exclusive")]
public sealed class CpsCallSiteTests : IDisposable
{
    private readonly bool _savedCpsMode = IlPredicateCompiler.CpsMode;

    public CpsCallSiteTests() => IlPredicateCompiler.CpsMode = true;

    public void Dispose() => IlPredicateCompiler.CpsMode = _savedCpsMode;

    private static int Fid(string name, int arity)
        => Shumway.Core.ModuleQualify.Mangle(
            Shumway.Core.AtomTable.Intern("user", permanent: true).Id,
            Shumway.Core.AtomTable.Intern(name, permanent: true).Id, arity);

    private static string Answer(PrologEngine e, string query)
    {
        var r = e.Query(query + ", term_to_atom(R, S).");
        Assert.True(r.Success, query);
        return r.Bindings["S"].ToString()!;
    }

    private const string Program = @"q(X) :- between(1, 2, Y), X is Y * 10.
r(1).
r(2).
t(X) :- r(X).
u(X) :- q(X).
";

    private PrologEngine Linked()
    {
        var e = new PrologEngine();
        e.IlPromotion.Threshold = 1_000_000;
        e.IlPromotion.BackgroundCompilation = false;
        e.ConsultString(Program);
        Assert.True(e.Query("true.").Success);
        Assert.True(e.Query("true.").Success);
        return e;
    }

    [Fact]
    public void MethodsOfCodeCompiledInAQuery_AreWhatTheNextQueryStartsWith()
    {
        var e = Linked();
        long walks = e.CallSiteWalks;
        e.IlPromotion.Threshold = 2;
        Assert.True(e.Query("forall(between(1, 200, _), q(_)).").Success);
        e.IlPromotion.Threshold = 1_000_000;
        Assert.NotNull(e.IlPromotion.TryGetCps(Fid("q", 1)));
        CallSiteRecord.SameAsAWalk(e, walks, CallSiteRecord.Whatever);
        Assert.Equal("[10,20]", Answer(e, "findall(X, u(X), R)"));
    }

    [Fact]
    public void MethodsOfCodeCompiledAhead_AreWhatTheNextQueryStartsWith()
    {
        var e = Linked();
        long walks = e.CallSiteWalks;
        Assert.True(e.WarmAllCompilable() > 0);
        Assert.NotNull(e.IlPromotion.TryGetCps(Fid("q", 1)));
        CallSiteRecord.SameAsAWalk(e, walks, CallSiteRecord.Whatever);
        Assert.Equal("[10,20]", Answer(e, "findall(X, u(X), R)"));
    }
}
