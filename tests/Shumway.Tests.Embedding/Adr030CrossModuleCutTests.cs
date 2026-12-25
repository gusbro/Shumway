using System.Linq;
using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>
/// ADR-030: a last clause ending in a trailing top-level <c>!</c> after a call
/// keeps the cut, the callee in another module or not. A call can bind an
/// attributed variable passed to it, so the cut stays even when the callee is
/// det (ADR-030, Attributed variables). Every test checks the observable
/// behaviour of the linked program.
/// </summary>
public class Adr030CrossModuleCutTests
{
    private static LinkResult Link(params (string Module, string Source)[] mods) =>
        ShmoLinker.Link(new LinkConfig
        {
            Objects = mods.Select(m => ShmoCompiler.CompileSource(m.Source, m.Module)).ToArray(),
            EntryPoints = new[] { new PredicateRef("main", 2) },
        });

    private static PrologEngine Load(LinkResult r)
    {
        Assert.True(r.Success, string.Join(", ", r.Diagnostics.Select(d => d.Message)));
        var e = new PrologEngine();
        e.LoadBundle(BundleReader.FromBytes(r.Bytes!));
        return e;
    }

    [Fact]
    public void CrossModuleDetCallee_TrailingCutKept_SemanticsIntact()
    {
        // a:main/2's last clause ends `check(X), R = pos, !.` — check/1 is
        // module b's public single-clause det predicate, and the cut stays.
        var r = Link(
            ("a", ":- public main/2.\n"
                + "main(X, R) :- X < 0, !, R = neg.\n"
                + "main(X, R) :- check(X), R = pos, !.\n"),
            ("b", ":- public check/1.\n"
                + "check(X) :- X > 0.\n"));
        var e = Load(r);
        Assert.True(e.Query("main(5, R), R == pos.").Success);
        Assert.Single(e.QueryAll("main(5, R)."));
        Assert.True(e.Query("main(-5, R), R == neg.").Success);
        Assert.Single(e.QueryAll("main(-5, R)."));
        Assert.False(e.Query("main(0, R).").Success);   // both clauses fail
    }

    [Fact]
    public void CrossModuleNondetCallee_TrailingCutKept()
    {
        // b:pick/1 is nondet: the last clause's trailing cut commits to pick's
        // first solution (eliding it would leak a second answer for a free X).
        var r = Link(
            ("a", ":- public main/2.\n"
                + "main(X, R) :- X == z, !, R = zed.\n"
                + "main(X, R) :- pick(X), R = got, !.\n"),
            ("b", ":- public pick/1.\n"
                + "pick(one).\n"
                + "pick(two).\n"));
        var e = Load(r);
        Assert.Single(e.QueryAll("main(X, R)."));       // committed to pick(one)
        Assert.True(e.Query("main(X, R), X == one, R == got.").Success);
    }

    [Fact]
    public void CrossModuleChain_CutKept_SemanticsIntact()
    {
        // a → b:outer → b:inner (both det): the trailing cut after the call
        // stays all the same.
        var r = Link(
            ("a", ":- public main/2.\n"
                + "main(X, R) :- X < 0, !, R = neg.\n"
                + "main(X, R) :- outer(X), R = big, !.\n"),
            ("b", ":- public outer/1.\n"
                + "outer(X) :- inner(X).\n"
                + "inner(X) :- X > 10.\n"));
        var e = Load(r);
        Assert.True(e.Query("main(50, R), R == big.").Success);
        Assert.Single(e.QueryAll("main(50, R)."));
        Assert.True(e.Query("main(-1, R), R == neg.").Success);
        Assert.False(e.Query("main(3, R).").Success);   // 3 not < 0, not > 10
    }

    [Fact]
    public void DynamicCallee_NeverDet_TrailingCutKept()
    {
        // b:flag/1 is dynamic: the cut commits to its first clause.
        var r = Link(
            ("a", ":- public main/2.\n"
                + "main(X, R) :- X == z, !, R = zed.\n"
                + "main(X, R) :- flag(X), R = up, !.\n"),
            ("b", ":- public flag/1.\n"
                + ":- dynamic flag/1.\n"
                + "flag(on).\n"
                + "flag(off).\n"));
        var e = Load(r);
        Assert.Single(e.QueryAll("main(X, R)."));       // committed to flag(on)
        Assert.True(e.Query("main(X, R), X == on.").Success);
    }

    [Fact]
    public void IntraModuleGuard_ThroughTheLinker_Behaves()
    {
        // The same in one module: the cut after the local call stays.
        var r = Link(
            ("a", ":- public main/2.\n"
                + "local(X) :- X > 0.\n"
                + "main(X, R) :- X < 0, !, R = neg.\n"
                + "main(X, R) :- local(X), R = pos, !.\n"));
        var e = Load(r);
        Assert.True(e.Query("main(3, R), R == pos.").Success);
        Assert.Single(e.QueryAll("main(3, R)."));
        Assert.True(e.Query("main(-3, R), R == neg.").Success);
        Assert.Single(e.QueryAll("main(-3, R)."));
    }
}
