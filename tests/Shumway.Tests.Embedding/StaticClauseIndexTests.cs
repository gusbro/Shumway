using Shumway.Embedding;
using Xunit;

namespace Shumway.Tests.Embedding;

/// <summary>The index clause/2 reads the static clauses from is taken from
/// the whole program once, and a load that only adds clauses extends it:
/// neither a load nor a new dynamic predicate takes it again from the whole
/// program.</summary>
public sealed class StaticClauseIndexTests
{
    private const string Clauses =
        "findall(H-B, (member(H, [p(_), s(_, _)]), clause(H, B)), L)";

    [Fact]
    public void ALoadThatOnlyAdds_ExtendsTheIndex()
    {
        var e = new PrologEngine();
        e.ConsultString(":- public p/1.\np(1).\np(2).\n");
        Assert.True(e.Query("findall(X, clause(p(X), true), L), L == [1, 2].").Success);
        long builds = e.StaticClauseIndexBuilds;
        Assert.True(builds > 0);

        e.ConsultString(":- public q/1.\np(3).\nq(1).\n");
        Assert.True(e.Query("assertz(d(1)).").Success);
        Assert.True(e.Query("findall(X, clause(p(X), true), L), L == [1, 2, 3], clause(q(1), true).").Success);

        Assert.Equal(builds, e.StaticClauseIndexBuilds);
    }

    /// <summary>Asked after each load, the index holds what a pass over the
    /// program finds: a module that defines a name the program defines too
    /// puts its clauses after the program's, wherever the program adds its
    /// own later.</summary>
    [Fact]
    public void TheExtendedIndex_IsTheOneAPassBuilds()
    {
        string[] loads =
        {
            ":- public p/1, s/2.\np(1).\ns --> [a].\n",
            "p(2).\ns --> [b].\n",
            ":- module(m, [t/0]).\nt.\np(10).\n",
            "p(3).\n",
        };
        var stepwise = new PrologEngine();
        foreach (string text in loads)
        {
            stepwise.ConsultString(text);
            Assert.True(stepwise.Query(Clauses + ".").Success);
        }
        var once = new PrologEngine();
        foreach (string text in loads) once.ConsultString(text);

        string expected = AstTermRenderer.Render(once.Query(Clauses + ".")["L"]!);
        Assert.Contains("p(10)", expected);
        Assert.Equal(expected, AstTermRenderer.Render(stepwise.Query(Clauses + ".")["L"]!));
    }

    /// <summary>A bundle's clauses of a predicate come after those a later
    /// load gives the same module, as a pass over the module puts them.</summary>
    [Fact]
    public void ABundlesClauses_AndALoadsOnTheSamePredicate()
    {
        var linked = ShmoLinker.Link(new LinkConfig
        {
            Objects = new[] { ShmoCompiler.CompileSource(":- public p/1.\nmain :- p(_).\np(1).\np(2).\n", "user") },
            EntryPoints = new[] { new PredicateRef("main", 0) },
        });
        Assert.True(linked.Success);
        PrologEngine Loaded()
        {
            var e = new PrologEngine();
            e.LoadBundle(BundleReader.FromBytes(linked.Bytes!));
            return e;
        }

        var stepwise = Loaded();
        Assert.True(stepwise.Query("findall(X, clause(p(X), true), L), L == [1, 2].").Success);
        stepwise.ConsultString("p(3).\n");
        var once = Loaded();
        once.ConsultString("p(3).\n");

        string expected = AstTermRenderer.Render(once.Query("findall(X, clause(p(X), true), L).")["L"]!);
        Assert.Contains("3", expected);
        Assert.Equal(expected, AstTermRenderer.Render(stepwise.Query("findall(X, clause(p(X), true), L).")["L"]!));
    }

    [Fact]
    public void ARestoredState_HasOnlyItsClauses()
    {
        var saved = new PrologEngine();
        saved.ConsultString(":- public p/1.\np(1).\n");
        byte[] state = saved.SaveStateToBytes();

        var e = new PrologEngine();
        e.ConsultString(":- public p/1, q/1.\np(5).\nq(1).\n");
        Assert.True(e.Query("clause(q(1), true), clause(p(5), true).").Success);
        e.RestoreStateFromBytes(state);

        Assert.True(e.Query(@"findall(X, clause(p(X), true), L), L == [1], \+ clause(q(_), _).").Success);
    }
}
